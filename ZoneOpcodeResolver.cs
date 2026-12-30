using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using FFXIVClientStructs.FFXIV.Client.Network;
using OmenTools;
using OmenTools.Info.Game.Packets.Upstream;
using OmenTools.Interop.Game.Models;

namespace TreeTools;

/// <summary>
///     基于当前进程内存动态解析区域封包上下行操作码（零硬编码版本号与操作码表）。
///     下行复用 <see cref="PacketDispatcher" /> 分发跳表逆向映射；上行优先复用 <see cref="UpstreamOpcode" /> 与发包函数字节码解析。
/// </summary>
public static unsafe class ZoneOpcodeResolver
{
    private static readonly Lazy<ResolverSnapshot> Snapshot = new(BuildSnapshot, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>下行分发跳表是否解析成功。</summary>
    public static bool IsDownstreamReady => Snapshot.Value.DownstreamReady;

    /// <summary>当前进程解析摘要信息，用于日志诊断。</summary>
    public static string DiagnosticSummary => Snapshot.Value.Summary;

    /// <summary>战利品模块所需的下行操作码集合。</summary>
    public static LootOpcodeSet Loot => Snapshot.Value.LootOpcodes;

    /// <summary>事件系统（含九宫幻卡）所需的上下行操作码集合。</summary>
    public static EventOpcodeSet Event => Snapshot.Value.EventOpcodes;

    /// <summary>自动雇员纯发包探险收发所需的上下行操作码集合。</summary>
    public static RetainerOpcodeSet Retainer => Snapshot.Value.RetainerOpcodes;

    /// <summary>查询某个原生下行处理函数在当前客户端中对应的全部操作码。</summary>
    public static ImmutableArray<ushort> GetDownstreamOpcodes(nint handlerAddress)
    {
        if (handlerAddress == 0)
            return [];

        return Snapshot.Value.DownstreamByHandler.TryGetValue((ulong)handlerAddress, out var opcodes)
            ? opcodes
            : [];
    }

    /// <summary>通过特征码定位原生下行处理函数，并查询当前客户端中对应的全部操作码。</summary>
    public static ImmutableArray<ushort> GetDownstreamOpcodes(CompSig handlerSig)
    {
        var address = TryScanSignature(handlerSig);
        return address == 0 ? [] : GetDownstreamOpcodes(address);
    }

    /// <summary>查询某个原生下行处理函数对应的唯一操作码。</summary>
    public static bool TryGetSingleDownstreamOpcode(nint handlerAddress, out ushort opcode)
    {
        var opcodes = GetDownstreamOpcodes(handlerAddress);
        if (opcodes.Length == 1)
        {
            opcode = opcodes[0];
            return true;
        }

        opcode = 0;
        return false;
    }

    /// <summary>从发包函数中按封包总长度匹配唯一上行操作码。</summary>
    public static bool TryGetUpstreamOpcodeByLength(nint functionAddress, uint packetLength, out ushort opcode, int maxScanBytes = 0x600)
    {
        opcode = 0;
        if (functionAddress == 0 || maxScanBytes <= 0)
            return false;

        var snapshot = Snapshot.Value;
        if (!snapshot.IsModuleValid)
            return false;

        var addr = (ulong)functionAddress;
        if (addr < snapshot.TextStart || addr >= snapshot.TextEnd)
            return false;

        var available = (int)Math.Min((ulong)maxScanBytes, snapshot.TextEnd - addr);
        var span = new ReadOnlySpan<byte>((byte*)functionAddress, available);
        if (!ZoneOpcodeParser.TryExtractUpstreamOpcodesByLength(span, out var map) ||
            !map.TryGetValue(packetLength, out var candidates) ||
            candidates.Count == 0)
            return false;

        opcode = candidates[0];
        return opcode != 0;
    }

    private static ResolverSnapshot BuildSnapshot()
    {
        if (!TryGetMainModuleLayout(out var imageBase, out var imageSize, out var textStart, out var textEnd))
            return ResolverSnapshot.Failed("module_layout_unavailable");

        var onReceivePtr = GetOnReceivePacketAddress();
        if (onReceivePtr == 0)
            return ResolverSnapshot.Failed("on_receive_packet_unavailable");

        var onReceiveVa = (ulong)onReceivePtr;
        if (onReceiveVa < textStart || onReceiveVa >= textEnd)
            return ResolverSnapshot.Failed($"on_receive_out_of_text:0x{onReceiveVa:X}");

        var scanSize = (int)Math.Min(0x2000UL, textEnd - onReceiveVa);
        var funcSpan = new ReadOnlySpan<byte>((byte*)onReceivePtr, scanSize);
        if (!ZoneOpcodeParser.TryParseOnReceiveSwitch(funcSpan, onReceiveVa, imageBase, out var sw))
            return ResolverSnapshot.Failed($"switch_dispatch_not_found:0x{onReceiveVa:X}");

        var moduleSpan = new ReadOnlySpan<byte>((byte*)imageBase, (int)Math.Min(imageSize, int.MaxValue));
        if (!ZoneOpcodeParser.TryBuildDownstreamHandlerMap(moduleSpan, imageBase, textStart, textEnd, sw, out var rawMap))
            return ResolverSnapshot.Failed($"jump_table_invalid:low={sw.LowCase},count={sw.CaseCount},jpt=0x{sw.JumpTableVa:X}");

        var mapBuilder = ImmutableDictionary.CreateBuilder<ulong, ImmutableArray<ushort>>();
        foreach (var (handler, ops) in rawMap)
            mapBuilder[handler] = [.. ops];
        var downstreamMap = mapBuilder.ToImmutable();

        var loot = ResolveLootOpcodes(downstreamMap);
        var evt = ResolveEventOpcodes(downstreamMap, textStart, textEnd);
        var retainer = ResolveRetainerOpcodes(downstreamMap, imageBase, textStart, textEnd, loot, evt);
        var summary =
            $"switch=[0x{sw.LowCase:X}..0x{sw.LowCase + sw.CaseCount - 1:X}] handlers={downstreamMap.Count} " +
            $"lootReady={loot.IsComplete}(item=0x{loot.LootItem:X},res=0x{loot.LootRollResult:X},msg=0x{loot.LootMessage:X},award=0x{loot.LootSlotAwarded:X},ac={loot.ActorControl.Length}) " +
            $"eventReady={evt.IsComplete}(trig=0x{evt.ClientTrigger:X},act2=0x{evt.EventAction2:X},act4=0x{evt.EventAction4:X},act8=0x{evt.EventAction8:X},finUp=0x{evt.EventFinishUp:X},start=0x{evt.EventStart:X},finDown=0x{evt.EventFinishDown:X},play={evt.EventPlay.Length},playN={evt.EventPlayN.Length},yield={evt.EventYield.Length},yieldStr=0x{evt.EventYieldString:X}) " +
            $"retainerReady={retainer.IsComplete}({retainer.Diagnostic})";

        return new ResolverSnapshot(true, true, textStart, textEnd, downstreamMap, loot, evt, retainer, summary);
    }

    private static LootOpcodeSet ResolveLootOpcodes(ImmutableDictionary<ulong, ImmutableArray<ushort>> map)
    {
        var lootItem = LookupSingle(map, TryScanSignature(SIG_LOOT_ITEM));
        var lootRollResult = LookupSingle(map, TryScanSignature(SIG_LOOT_ROLL_RESULT));
        var lootMessage = LookupSingle(map, TryScanSignature(SIG_LOOT_MESSAGE));
        var lootSlotAwarded = LookupSingle(map, TryScanSignature(SIG_LOOT_SLOT_AWARDED));

        var actorControlAddr = (nint)PacketDispatcher.MemberFunctionPointers.HandleActorControlPacket;
        if (actorControlAddr == 0)
            actorControlAddr = TryScanSignature(SIG_HANDLE_ACTOR_CONTROL);

        var actorControl = LookupAll(map, actorControlAddr);
        return new LootOpcodeSet(lootItem, lootRollResult, lootMessage, lootSlotAwarded, actorControl);
    }

    private static EventOpcodeSet ResolveEventOpcodes(
        ImmutableDictionary<ulong, ImmutableArray<ushort>> map,
        ulong textStart,
        ulong textEnd)
    {
        var eventStart = LookupSingle(map, TryScanSignature(SIG_HANDLE_EVENT_START));
        var eventFinishDown = LookupSingle(map, TryScanSignature(SIG_HANDLE_EVENT_FINISH));

        var eventPlayAddr = (nint)PacketDispatcher.MemberFunctionPointers.HandleEventPlayPacket;
        if (eventPlayAddr == 0)
            eventPlayAddr = TryScanSignature(SIG_HANDLE_EVENT_PLAY);
        var eventPlay = LookupAll(map, eventPlayAddr);

        var eventPlayN = LookupAll(map, TryScanSignature(SIG_HANDLE_EVENT_PLAY_N));

        var eventYieldAddr = (nint)PacketDispatcher.MemberFunctionPointers.HandleEventYieldPacket;
        if (eventYieldAddr == 0)
            eventYieldAddr = TryScanSignature(SIG_HANDLE_EVENT_YIELD);
        var eventYield = LookupAll(map, eventYieldAddr);

        var eventYieldStr = LookupSingle(map, TryScanSignature(SIG_HANDLE_EVENT_YIELD_STR));
        var eventYieldStrN = LookupAll(map, TryScanSignature(SIG_HANDLE_EVENT_YIELD_STR_N));

        // 上行 ExecuteCommand / ClientTrigger (Length = 0x30)：优先扫描发包函数字节码，其次复用 OmenTools.UpstreamOpcode
        var clientTrigger = ExtractSingleUpstream(TryScanSignature(SIG_SEND_EXECUTE_COMMAND_CALL), 0x30, textStart, textEnd, 0x120);
        if (clientTrigger == 0)
            clientTrigger = TryReadOmenUpstream(() => UpstreamOpcode.ExecuteCommandOpcode);

        // 上行 SendEventCompletePacket (Length = 0x20)：优先扫描 FFCS 指针函数，其次回退特征码和 OmenTools
        var sendCompleteAddr = (nint)PacketDispatcher.MemberFunctionPointers.SendEventCompletePacket;
        if (sendCompleteAddr == 0)
            sendCompleteAddr = TryScanSignature(SIG_SEND_EVENT_COMPLETE);

        var completeMap = ExtractUpstreamMap(sendCompleteAddr, textStart, textEnd, 0x480);
        var eventFinishUp = GetFirstOrZero(completeMap, 0x20);
        if (eventFinishUp == 0)
            eventFinishUp = TryReadOmenUpstream(() => UpstreamOpcode.EventCompleteOpcode);
        var eventCompleteAll = FlattenDistinct(completeMap);

        // 上行 SendEventAction (32/40/56/88/152/280/536/1048)：直接扫描 8 档长度对应操作码
        var sendActionAddr = TryScanSignature(SIG_SEND_EVENT_ACTION);
        var actionMap = ExtractUpstreamMap(sendActionAddr, textStart, textEnd, 0x480);
        var eventAction2 = GetFirstOrZero(actionMap, 0x20);
        if (eventAction2 == 0)
            eventAction2 = TryReadOmenUpstream(() => UpstreamOpcode.EventActionOpcode);
        var eventAction4 = GetFirstOrZero(actionMap, 0x28);
        var eventAction8 = GetFirstOrZero(actionMap, 0x38);
        var eventActionAll = FlattenDistinct(actionMap);

        return new EventOpcodeSet(
            clientTrigger,
            eventAction2,
            eventAction4,
            eventAction8,
            eventFinishUp,
            eventActionAll,
            eventCompleteAll,
            eventStart,
            eventFinishDown,
            eventPlay,
            eventPlayN,
            eventYield,
            eventYieldStr,
            eventYieldStrN);
    }

    private static RetainerOpcodeSet ResolveRetainerOpcodes(
        ImmutableDictionary<ulong, ImmutableArray<ushort>> downstreamMap,
        ulong imageBase,
        ulong textStart,
        ulong textEnd,
        LootOpcodeSet loot,
        EventOpcodeSet evt)
    {
        var eventStartUp = TryReadOmenUpstream(() => UpstreamOpcode.EventStartOpcode);
        var eventCompleteUp = evt.EventFinishUp != 0
            ? evt.EventFinishUp
            : TryReadOmenUpstream(() => UpstreamOpcode.EventCompleteOpcode);
        var executeCommandUp = evt.ClientTrigger != 0
            ? evt.ClientTrigger
            : TryReadOmenUpstream(() => UpstreamOpcode.ExecuteCommandOpcode);
        if (eventStartUp == 0 || eventCompleteUp == 0 || executeCommandUp == 0 ||
            eventStartUp == eventCompleteUp || eventStartUp == executeCommandUp || eventCompleteUp == executeCommandUp)
            return RetainerOpcodeSet.Failed("upstream_invalid");

        var selected = LookupSingle(downstreamMap, TryScanSignature(SIG_HANDLE_RETAINER_SELECTED));
        var control = LookupSingle(downstreamMap, TryScanSignature(SIG_HANDLE_ACTOR_CONTROL_SELF));
        var rosterOps = LookupAll(downstreamMap, TryScanSignature(SIG_HANDLE_RETAINER_ROSTER));
        if (selected == 0)
            return RetainerOpcodeSet.Failed("retainer_selected_sig_not_found");
        if (control == 0 || (!loot.ActorControl.IsDefaultOrEmpty && !loot.IsActorControl(control)))
            return RetainerOpcodeSet.Failed($"actor_control_self_invalid:0x{control:X}");
        if (rosterOps.Length != 2)
            return RetainerOpcodeSet.Failed($"retainer_roster_ops_invalid:{rosterOps.Length}");
        if (evt.EventStart == 0 || evt.EventFinishDown == 0 || evt.EventPlay.Length != 8)
            return RetainerOpcodeSet.Failed($"event_ops_incomplete:start=0x{evt.EventStart:X},fin=0x{evt.EventFinishDown:X},play={evt.EventPlay.Length}");

        var scanner = DService.Instance().SigScanner;
        if (!scanner.TryScanText(SIG_ZONE_DOWN_DISPATCHER.Signature, out var dispatcher) || dispatcher == 0)
            return RetainerOpcodeSet.Failed("zonedown_sig_not_found");

        var matches = scanner.ScanAllText(SIG_ZONE_DOWN_DISPATCHER.Signature);
        if (matches.Length != 1 || matches[0] != dispatcher)
            return RetainerOpcodeSet.Failed("zonedown_sig_ambiguous");

        var dispatcherVa = (ulong)dispatcher;
        if (dispatcherVa < textStart || dispatcherVa >= textEnd || textEnd - textStart > int.MaxValue)
            return RetainerOpcodeSet.Failed("zonedown_out_of_text");

        var textSpan = new ReadOnlySpan<byte>((byte*)textStart, (int)(textEnd - textStart));
        var textRva = checked((int)(textStart - imageBase));
        var entryOffset = checked((int)(dispatcherVa - textStart));
        if (!ZoneOpcodeParser.TryParseZoneDownOpcodeSlots(textSpan, textRva, entryOffset, out var opcodeToSlot, out var parseError))
            return RetainerOpcodeSet.Failed(parseError);

        if (!ZoneOpcodeParser.TryResolveRetainerRelativeDownstream(
                opcodeToSlot,
                evt.EventStart,
                evt.EventFinishDown,
                rosterOps.AsSpan(),
                evt.EventPlay.AsSpan(),
                out var entry,
                out var summary,
                out var listScene,
                out var menuScene,
                out var resultScene,
                out var relativeError))
            return RetainerOpcodeSet.Failed(relativeError);

        var started = evt.EventStart;
        var finished = evt.EventFinishDown;
        ReadOnlySpan<ushort> down = [entry, summary, selected, control, started, listScene, menuScene, resultScene, finished];
        for (var i = 0; i < down.Length; i++)
        {
            if (down[i] == 0)
                return RetainerOpcodeSet.Failed("downstream_zero");
            for (var j = i + 1; j < down.Length; j++)
            {
                if (down[i] == down[j])
                    return RetainerOpcodeSet.Failed("downstream_duplicate");
            }
        }

        return new RetainerOpcodeSet(
            eventStartUp,
            eventCompleteUp,
            executeCommandUp,
            entry,
            summary,
            selected,
            control,
            started,
            listScene,
            menuScene,
            resultScene,
            finished,
            $"ok(slots={opcodeToSlot.Count},up=0x{eventStartUp:X}/0x{eventCompleteUp:X}/0x{executeCommandUp:X})");
    }

    private static ushort ExtractSingleUpstream(nint functionAddress, uint length, ulong textStart, ulong textEnd, int maxScanBytes)
    {
        var map = ExtractUpstreamMap(functionAddress, textStart, textEnd, maxScanBytes);
        return GetFirstOrZero(map, length);
    }

    private static Dictionary<uint, List<ushort>> ExtractUpstreamMap(nint functionAddress, ulong textStart, ulong textEnd, int maxScanBytes)
    {
        if (functionAddress == 0)
            return [];

        var addr = (ulong)functionAddress;
        if (addr < textStart || addr >= textEnd)
            return [];

        var available = (int)Math.Min((ulong)maxScanBytes, textEnd - addr);
        var span = new ReadOnlySpan<byte>((byte*)functionAddress, available);
        return ZoneOpcodeParser.TryExtractUpstreamOpcodesByLength(span, out var map) ? map : [];
    }

    private static ushort GetFirstOrZero(Dictionary<uint, List<ushort>> map, uint length) =>
        map.TryGetValue(length, out var list) && list.Count > 0 ? list[0] : (ushort)0;

    private static ImmutableArray<ushort> FlattenDistinct(Dictionary<uint, List<ushort>> map)
    {
        if (map.Count == 0)
            return [];

        var set = new SortedSet<ushort>();
        foreach (var (_, list) in map)
        {
            foreach (var op in list)
            {
                if (op != 0)
                    set.Add(op);
            }
        }

        return [.. set];
    }

    private static ushort LookupSingle(ImmutableDictionary<ulong, ImmutableArray<ushort>> map, nint address)
    {
        var ops = LookupAll(map, address);
        return ops.Length == 1 ? ops[0] : (ushort)0;
    }

    private static ImmutableArray<ushort> LookupAll(ImmutableDictionary<ulong, ImmutableArray<ushort>> map, nint address)
    {
        if (address == 0)
            return [];

        return map.TryGetValue((ulong)address, out var ops) ? ops : [];
    }

    private static nint GetOnReceivePacketAddress()
    {
        var vt = PacketDispatcher.StaticVirtualTablePointer;
        return vt == null ? 0 : (nint)vt->OnReceivePacket;
    }

    private static nint TryScanSignature(CompSig sig) =>
        DService.Instance().SigScanner.TryScanText(sig.Signature, out var address) ? address : 0;

    private static ushort TryReadOmenUpstream(Func<int> reader)
    {
        try
        {
            var value = reader();
            return value is > 0 and <= ushort.MaxValue ? (ushort)value : (ushort)0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static bool TryGetMainModuleLayout(out ulong imageBase, out uint imageSize, out ulong textStart, out ulong textEnd)
    {
        imageBase = 0;
        imageSize = 0;
        textStart = 0;
        textEnd = 0;

        try
        {
            using var process = Process.GetCurrentProcess();
            var module = process.MainModule;
            if (module == null || module.BaseAddress == 0 || module.ModuleMemorySize < 0x1000)
                return false;

            var baseAddr = (ulong)module.BaseAddress;
            var headerSpan = new ReadOnlySpan<byte>((byte*)module.BaseAddress, Math.Min(module.ModuleMemorySize, 0x1000));
            if (headerSpan.Length < 0x40 || headerSpan[0] != (byte)'M' || headerSpan[1] != (byte)'Z')
                return false;

            var eLfanew = BinaryPrimitives.ReadInt32LittleEndian(headerSpan[0x3C..]);
            if (eLfanew <= 0 || eLfanew > headerSpan.Length - 0x108)
                return false;

            if (BinaryPrimitives.ReadUInt32LittleEndian(headerSpan[eLfanew..]) != 0x00004550)
                return false;

            var numberOfSections = BinaryPrimitives.ReadUInt16LittleEndian(headerSpan[(eLfanew + 6)..]);
            var sizeOfOptionalHeader = BinaryPrimitives.ReadUInt16LittleEndian(headerSpan[(eLfanew + 20)..]);
            var sizeOfImage = BinaryPrimitives.ReadUInt32LittleEndian(headerSpan[(eLfanew + 0x50)..]);
            if (sizeOfImage < 0x1000 || sizeOfImage > (uint)module.ModuleMemorySize)
                sizeOfImage = (uint)module.ModuleMemorySize;

            var sectionOffset = eLfanew + 24 + sizeOfOptionalHeader;
            for (var i = 0; i < numberOfSections && sectionOffset + 40 <= headerSpan.Length; i++, sectionOffset += 40)
            {
                var name = headerSpan.Slice(sectionOffset, 8);
                if (name[0] == (byte)'.' && name[1] == (byte)'t' && name[2] == (byte)'e' &&
                    name[3] == (byte)'x' && name[4] == (byte)'t' && name[5] == 0)
                {
                    var virtualSize = BinaryPrimitives.ReadUInt32LittleEndian(headerSpan[(sectionOffset + 8)..]);
                    var virtualAddress = BinaryPrimitives.ReadUInt32LittleEndian(headerSpan[(sectionOffset + 12)..]);
                    var rawSize = BinaryPrimitives.ReadUInt32LittleEndian(headerSpan[(sectionOffset + 16)..]);
                    var sectionSize = Math.Max(virtualSize, rawSize);
                    if (virtualAddress == 0 || sectionSize == 0 || virtualAddress + sectionSize > sizeOfImage)
                        return false;

                    imageBase = baseAddr;
                    imageSize = sizeOfImage;
                    textStart = baseAddr + virtualAddress;
                    textEnd = textStart + sectionSize;
                    return true;
                }
            }

            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private sealed record ResolverSnapshot(
        bool IsModuleValid,
        bool DownstreamReady,
        ulong TextStart,
        ulong TextEnd,
        ImmutableDictionary<ulong, ImmutableArray<ushort>> DownstreamByHandler,
        LootOpcodeSet LootOpcodes,
        EventOpcodeSet EventOpcodes,
        RetainerOpcodeSet RetainerOpcodes,
        string Summary)
    {
        public static ResolverSnapshot Failed(string reason) => new(
            false,
            false,
            0,
            0,
            ImmutableDictionary<ulong, ImmutableArray<ushort>>.Empty,
            LootOpcodeSet.Empty,
            EventOpcodeSet.Empty,
            RetainerOpcodeSet.Failed(reason),
            reason);
    }

    // 版本更新维护说明（优先查这里，不要回退为硬编码表或大改业务状态机）：
    // 1. 常规小更新仅轮换 opcode 时本类自动解析，无需改代码；若日志中 DiagnosticSummary 显示某项为 0 / []：
    //    - switch_dispatch_not_found / jump_table_invalid：先核对 PacketDispatcher::OnReceivePacket 跳表编译形态（TryParseOnReceiveSwitch）。
    //    - 仅个别下行/上行项为 0：只更新下方对应 SIG_* 特征码（或核对 ResolveEventOpcodes 中的包长 0x20/0x28/0x38/0x30）即可。
    //    - 若是 FFCS 成员指针（OnReceivePacket / HandleEventPlayPacket / HandleEventYieldPacket / SendEventCompletePacket）暂时失效，等待上游更新。
    #region 特征码常量（均在国服 2026.11.25 / MD5 90ad4619e7d4bf7f7338edc2cb11d381 中验证 .text 唯一命中）

    private static readonly CompSig SIG_LOOT_ITEM =
        new("48 89 74 24 ?? 57 48 81 EC ?? ?? ?? ?? 48 8B F2 48 8B F9 8B 12");

    private static readonly CompSig SIG_LOOT_ROLL_RESULT =
        new("40 53 48 83 EC ?? 0F B6 42 08 48 8B DA");

    private static readonly CompSig SIG_LOOT_MESSAGE =
        new("4C 8B DC 55 41 56 49 8D 6B ?? 48 81 EC ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 45 ?? 48 8B 0D ?? ?? ?? ?? 49 89 5B ?? 48 8B DA");

    private static readonly CompSig SIG_LOOT_SLOT_AWARDED =
        new("48 89 5C 24 ?? 57 48 83 EC ?? 44 8B 12");

    private static readonly CompSig SIG_HANDLE_ACTOR_CONTROL =
        new("40 55 53 57 41 54 41 56 48 8D AC 24 ?? ?? ?? ?? B8 ?? ?? ?? ?? E8 ?? ?? ?? ?? 48 2B E0 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 85 ?? ?? ?? ?? 8B 85 ?? ?? ?? ?? 8B F9");

    private static readonly CompSig SIG_HANDLE_EVENT_PLAY =
        new("48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 57 48 83 EC ?? B8 00 00 00 E0");

    private static readonly CompSig SIG_HANDLE_EVENT_PLAY_N =
        new("48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 57 48 83 EC ?? 41 0F B6 D9 49 8B F8 0F B7 F2");

    private static readonly CompSig SIG_HANDLE_EVENT_YIELD =
        new("48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 57 48 83 EC 30 49 8B D9 41 0F B6 F8 0F B7 F2 8B E9 E8 ?? ?? ?? ?? 44 0F B6 54 24 ??");

    private static readonly CompSig SIG_HANDLE_EVENT_YIELD_STR =
        new("48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 57 48 83 EC ?? 49 8B D9 41 0F B6 F8 0F B7 F2 8B E9 E8 ?? ?? ?? ?? 44 0F B6 CF");

    private static readonly CompSig SIG_HANDLE_EVENT_YIELD_STR_N =
        new("48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 57 48 83 EC ?? 49 8B D9 41 0F B6 F8 0F B7 F2 8B E9 E8 ?? ?? ?? ?? 44 0F B6 54 24 ?? 44 0F B6 CF 44 88 54 24 ?? 44 0F B7 C6 4C 8B 54 24 ??");

    private static readonly CompSig SIG_HANDLE_EVENT_START =
        new("48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 57 48 83 EC ?? 41 8B D9 41 0F B6 F8 48 8B F2 8B E9 E8 ?? ?? ?? ?? 44 0F B6 54 24 ??");

    private static readonly CompSig SIG_HANDLE_EVENT_FINISH =
        new("48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 57 48 83 EC ?? 41 8B D9 41 8B F8 0F B6 F2");

    private static readonly CompSig SIG_SEND_EVENT_ACTION =
        new("4C 8B DC 49 89 73 ?? 55 41 56 41 57 49 8D AB ?? ?? ?? ?? 48 81 EC ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 85 ?? ?? ?? ?? F6 05 ?? ?? ?? ?? ?? 41 0F B6 F0");

    private static readonly CompSig SIG_SEND_EVENT_COMPLETE =
        new("4C 8B DC 49 89 73 ?? 55 41 56 41 57 49 8D AB ?? ?? ?? ?? 48 81 EC ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 85 ?? ?? ?? ?? F6 05 ?? ?? ?? ?? ?? 41 8B F0 44 0F B7");

    private static readonly CompSig SIG_SEND_EXECUTE_COMMAND_CALL =
        new("E8 ?? ?? ?? ?? FE 43 18");

    private static readonly CompSig SIG_HANDLE_RETAINER_SELECTED =
        new("40 55 53 57 48 8D 6C 24 ?? 48 81 EC ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 45 ?? 48 8B 0D ?? ?? ?? ?? 48 8B FA");

    private static readonly CompSig SIG_HANDLE_ACTOR_CONTROL_SELF =
        new("48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 57 41 56 41 57 48 83 EC ?? 33 FF 48 8B D9 41 0F B7 08");

    private static readonly CompSig SIG_HANDLE_RETAINER_ROSTER =
        new("48 89 5C 24 ?? 48 89 74 24 ?? 57 48 81 EC ?? ?? ?? ?? 48 8B F1 49 8B F8 41 0F B7 48 02");

    private static readonly CompSig SIG_ZONE_DOWN_DISPATCHER =
        new("49 8B 40 ?? 4C 8B 50 ?? 41 0F B7 42");

    #endregion
}

/// <summary>战利品模块动态解析得到的下行操作码集合。</summary>
public readonly record struct LootOpcodeSet(
    ushort LootItem,
    ushort LootRollResult,
    ushort LootMessage,
    ushort LootSlotAwarded,
    ImmutableArray<ushort> ActorControl)
{
    public static LootOpcodeSet Empty { get; } = new(0, 0, 0, 0, []);

    public bool IsComplete =>
        LootItem != 0 &&
        LootRollResult != 0 &&
        LootMessage != 0 &&
        LootSlotAwarded != 0 &&
        !ActorControl.IsDefaultOrEmpty;

    public bool IsActorControl(int opcode)
    {
        if (ActorControl.IsDefaultOrEmpty || opcode is <= 0 or > ushort.MaxValue)
            return false;

        var value = (ushort)opcode;
        foreach (var candidate in ActorControl)
        {
            if (candidate == value)
                return true;
        }

        return false;
    }
}

/// <summary>事件系统（含九宫幻卡）动态解析得到的上下行操作码集合。</summary>
public readonly record struct EventOpcodeSet(
    ushort ClientTrigger,
    ushort EventAction2,
    ushort EventAction4,
    ushort EventAction8,
    ushort EventFinishUp,
    ImmutableArray<ushort> EventActionAll,
    ImmutableArray<ushort> EventCompleteAll,
    ushort EventStart,
    ushort EventFinishDown,
    ImmutableArray<ushort> EventPlay,
    ImmutableArray<ushort> EventPlayN,
    ImmutableArray<ushort> EventYield,
    ushort EventYieldString,
    ImmutableArray<ushort> EventYieldStringN)
{
    public static EventOpcodeSet Empty { get; } = new(0, 0, 0, 0, 0, [], [], 0, 0, [], [], [], 0, []);

    public bool IsComplete =>
        ClientTrigger != 0 &&
        EventAction2 != 0 &&
        EventAction4 != 0 &&
        EventAction8 != 0 &&
        EventFinishUp != 0 &&
        EventStart != 0 &&
        EventFinishDown != 0 &&
        !EventPlay.IsDefaultOrEmpty &&
        !EventPlayN.IsDefaultOrEmpty &&
        !EventYield.IsDefaultOrEmpty;

    public bool IsEventPlayOrStart(int opcode) =>
        opcode == EventStart || Contains(EventPlay, opcode);

    public bool IsEventPlayN(int opcode) =>
        Contains(EventPlayN, opcode);

    public bool IsEventYield(int opcode) =>
        Contains(EventYield, opcode);

    public bool IsEventYieldString(int opcode) =>
        opcode == EventYieldString || Contains(EventYieldStringN, opcode);

    public bool IsTrackedUpstream(int opcode) =>
        opcode == ClientTrigger || Contains(EventActionAll, opcode) || Contains(EventCompleteAll, opcode);

    private static bool Contains(ImmutableArray<ushort> list, int opcode)
    {
        if (list.IsDefaultOrEmpty || opcode is <= 0 or > ushort.MaxValue)
            return false;

        var value = (ushort)opcode;
        foreach (var candidate in list)
        {
            if (candidate == value)
                return true;
        }

        return false;
    }
}

/// <summary>自动雇员纯发包探险收发动态解析得到的上下行操作码集合。</summary>
public readonly record struct RetainerOpcodeSet(
    ushort EventStart,
    ushort EventComplete,
    ushort ExecuteCommand,
    ushort Entry,
    ushort Summary,
    ushort Selected,
    ushort Control,
    ushort Started,
    ushort ListScene,
    ushort MenuScene,
    ushort ResultScene,
    ushort Finished,
    string Diagnostic)
{
    public static RetainerOpcodeSet Failed(string reason) =>
        new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, reason);

    public bool IsComplete =>
        EventStart != 0 &&
        EventComplete != 0 &&
        ExecuteCommand != 0 &&
        Entry != 0 &&
        Summary != 0 &&
        Selected != 0 &&
        Control != 0 &&
        Started != 0 &&
        ListScene != 0 &&
        MenuScene != 0 &&
        ResultScene != 0 &&
        Finished != 0;
}

/// <summary>
///     纯字节解析内核：解析 x64 指令长度、下行分发跳表以及上行发包函数的 (Opcode, Length) 立即数对。
///     不依赖游戏运行态，可在独立测试中直接对真实机器码进行验证。
/// </summary>
public static class ZoneOpcodeParser
{
    public readonly record struct SwitchTableInfo(
        int LowCase,
        int CaseCount,
        ulong JumpTableVa,
        ulong DefaultTargetVa,
        ulong SwitchJumpVa);

    /// <summary>在 <c>PacketDispatcher::OnReceivePacket</c> 字节切片中自动定位主 switch 跳表参数。</summary>
    public static bool TryParseOnReceiveSwitch(
        ReadOnlySpan<byte> functionBytes,
        ulong functionVa,
        ulong imageBase,
        out SwitchTableInfo info)
    {
        info = default;
        if (functionBytes.Length < 40 || imageBase == 0)
            return false;

        for (var i = 0; i <= functionBytes.Length - 32; i++)
        {
            // 匹配 lea r64, [rip + disp32]，目标必须正好等于 PE ImageBase
            var b0 = functionBytes[i];
            if (b0 is not (0x48 or 0x4C) || functionBytes[i + 1] != 0x8D || (functionBytes[i + 2] & 0xC7) != 0x05)
                continue;

            var disp = BinaryPrimitives.ReadInt32LittleEndian(functionBytes[(i + 3)..]);
            var target = unchecked(functionVa + (ulong)i + 7UL + (ulong)disp);
            if (target != imageBase)
                continue;

            uint jptRva = 0;
            var jmpOffset = -1;
            var scanEnd = Math.Min(functionBytes.Length - 8, i + 28);
            for (var k = i + 7; k < scanEnd; k++)
            {
                if (functionBytes[k] == 0x8B &&
                    (functionBytes[k + 1] & 0xC7) == 0x84 &&
                    (functionBytes[k + 2] & 0xC0) == 0x80)
                {
                    jptRva = BinaryPrimitives.ReadUInt32LittleEndian(functionBytes[(k + 3)..]);
                }
                else if (functionBytes[k] is (0x41 or 0x44 or 0x45) &&
                         functionBytes[k + 1] == 0x8B &&
                         (functionBytes[k + 2] & 0xC7) == 0x84 &&
                         (functionBytes[k + 3] & 0xC0) == 0x80)
                {
                    jptRva = BinaryPrimitives.ReadUInt32LittleEndian(functionBytes[(k + 4)..]);
                }

                if (functionBytes[k] == 0xFF && functionBytes[k + 1] is >= 0xE0 and <= 0xE7)
                {
                    jmpOffset = k;
                    break;
                }
            }

            if (jptRva == 0 || jmpOffset < 0)
                continue;

            ulong defaultTarget = 0;
            uint maxIndex = 0;
            var lowCase = -1;
            var backLimit = Math.Max(0, i - 32);
            for (var k = i - 6; k >= backLimit; k--)
            {
                if (functionBytes[k] != 0x0F || functionBytes[k + 1] != 0x87)
                    continue;

                var rel = BinaryPrimitives.ReadInt32LittleEndian(functionBytes[(k + 2)..]);
                defaultTarget = unchecked(functionVa + (ulong)k + 6UL + (ulong)rel);

                int cmpStart;
                int cmpReg;
                if (k >= 6 && functionBytes[k - 6] == 0x81 && functionBytes[k - 5] >= 0xF8)
                {
                    maxIndex = BinaryPrimitives.ReadUInt32LittleEndian(functionBytes[(k - 4)..]);
                    var hasRexB = k >= 7 && functionBytes[k - 7] == 0x41;
                    cmpStart = hasRexB ? k - 7 : k - 6;
                    cmpReg = (functionBytes[k - 5] & 7) | (hasRexB ? 8 : 0);
                }
                else if (k >= 5 && functionBytes[k - 5] == 0x3D)
                {
                    maxIndex = BinaryPrimitives.ReadUInt32LittleEndian(functionBytes[(k - 4)..]);
                    cmpStart = k - 5;
                    cmpReg = 0;
                }
                else
                {
                    continue;
                }

                if (maxIndex is < 0x80 or > 0x4000)
                    continue;

                var addLimit = Math.Max(0, cmpStart - 24);
                for (var m = cmpStart - 3; m >= addLimit; m--)
                {
                    var hasRexB = m > 0 && functionBytes[m - 1] == 0x41;
                    if (functionBytes[m] == 0x83 &&
                        (functionBytes[m + 1] is >= 0xC0 and <= 0xC7 || functionBytes[m + 1] is >= 0xE8 and <= 0xEF))
                    {
                        var reg = (functionBytes[m + 1] & 7) | (hasRexB ? 8 : 0);
                        if (reg == cmpReg)
                        {
                            var imm = (sbyte)functionBytes[m + 2];
                            lowCase = functionBytes[m + 1] < 0xC8 ? -imm : imm;
                            break;
                        }
                    }

                    if (m + 6 <= cmpStart &&
                        functionBytes[m] == 0x81 &&
                        (functionBytes[m + 1] is >= 0xC0 and <= 0xC7 || functionBytes[m + 1] is >= 0xE8 and <= 0xEF))
                    {
                        var reg = (functionBytes[m + 1] & 7) | (hasRexB ? 8 : 0);
                        if (reg == cmpReg)
                        {
                            var imm = BinaryPrimitives.ReadInt32LittleEndian(functionBytes[(m + 2)..]);
                            lowCase = functionBytes[m + 1] < 0xC8 ? -imm : imm;
                            break;
                        }
                    }
                }

                break;
            }

            if (defaultTarget != 0 && maxIndex != 0 && lowCase is >= 0 and <= 0x1000)
            {
                info = new SwitchTableInfo(
                    lowCase,
                    (int)maxIndex + 1,
                    imageBase + jptRva,
                    defaultTarget,
                    functionVa + (ulong)jmpOffset);
                return true;
            }
        }

        return false;
    }

    /// <summary>遍历分发跳表与各 case 控制流，建立“原生处理函数 VA -> 下行操作码列表”反向索引。</summary>
    public static bool TryBuildDownstreamHandlerMap(
        ReadOnlySpan<byte> moduleBytes,
        ulong imageBase,
        ulong textStartVa,
        ulong textEndVa,
        SwitchTableInfo sw,
        out Dictionary<ulong, List<ushort>> handlerToOpcodes)
    {
        handlerToOpcodes = [];
        if (sw.CaseCount is <= 0 or > 0x4000 || sw.JumpTableVa < imageBase)
            return false;

        var jptOffset = sw.JumpTableVa - imageBase;
        var jptBytes = (ulong)sw.CaseCount * 4UL;
        if (jptOffset + jptBytes > (ulong)moduleBytes.Length)
            return false;

        if (sw.DefaultTargetVa <= sw.SwitchJumpVa)
            return false;

        var visited = new HashSet<ulong>(32);
        var worklist = new Stack<ulong>(16);
        var caseCalls = new HashSet<ulong>(8);
        var seenOpcodes = new Dictionary<ulong, HashSet<ushort>>();

        for (var i = 0; i < sw.CaseCount; i++)
        {
            var rva = BinaryPrimitives.ReadInt32LittleEndian(moduleBytes[(int)(jptOffset + (ulong)i * 4UL)..]);
            var caseVa = unchecked(imageBase + (ulong)rva);
            if (caseVa == sw.DefaultTargetVa || caseVa <= sw.SwitchJumpVa || caseVa >= sw.DefaultTargetVa)
                continue;

            var opcodeVal = sw.LowCase + i;
            if (opcodeVal is <= 0 or > ushort.MaxValue)
                continue;

            var opcode = (ushort)opcodeVal;
            visited.Clear();
            worklist.Clear();
            caseCalls.Clear();
            worklist.Push(caseVa);

            var steps = 0;
            while (worklist.Count > 0 && steps < 128)
            {
                var cur = worklist.Pop();
                while (!visited.Contains(cur) && steps < 128 && cur > sw.SwitchJumpVa && cur < sw.DefaultTargetVa)
                {
                    visited.Add(cur);
                    steps++;

                    var curOffset = (int)(cur - imageBase);
                    if (!TryGetInstructionLength(moduleBytes, curOffset, out var insnLen))
                        break;

                    var b0 = moduleBytes[curOffset];
                    if (b0 == 0xE8 && insnLen == 5)
                    {
                        var rel = BinaryPrimitives.ReadInt32LittleEndian(moduleBytes[(curOffset + 1)..]);
                        var dst = unchecked(cur + 5UL + (ulong)rel);
                        if (dst >= textStartVa && dst < textEndVa)
                        {
                            caseCalls.Add(dst);
                            var resolved = FollowJumpThunk(moduleBytes, imageBase, textStartVa, textEndVa, dst);
                            if (resolved != dst)
                                caseCalls.Add(resolved);
                        }
                    }
                    else if (b0 == 0xE9 && insnLen == 5)
                    {
                        var rel = BinaryPrimitives.ReadInt32LittleEndian(moduleBytes[(curOffset + 1)..]);
                        var dst = unchecked(cur + 5UL + (ulong)rel);
                        if (dst > sw.SwitchJumpVa && dst < sw.DefaultTargetVa)
                        {
                            worklist.Push(dst);
                        }
                        else if (dst >= textStartVa && dst < textEndVa && (dst < sw.SwitchJumpVa - 0x2000UL || dst > sw.DefaultTargetVa + 0x400UL))
                        {
                            caseCalls.Add(dst);
                            var resolved = FollowJumpThunk(moduleBytes, imageBase, textStartVa, textEndVa, dst);
                            if (resolved != dst)
                                caseCalls.Add(resolved);
                        }

                        break;
                    }
                    else if (b0 == 0xEB && insnLen == 2)
                    {
                        var rel = (sbyte)moduleBytes[curOffset + 1];
                        var dst = unchecked(cur + 2UL + (ulong)rel);
                        if (dst > sw.SwitchJumpVa && dst < sw.DefaultTargetVa)
                            worklist.Push(dst);
                        break;
                    }
                    else if (b0 is >= 0x70 and <= 0x7F && insnLen == 2)
                    {
                        var rel = (sbyte)moduleBytes[curOffset + 1];
                        var dst = unchecked(cur + 2UL + (ulong)rel);
                        if (dst > sw.SwitchJumpVa && dst < sw.DefaultTargetVa)
                            worklist.Push(dst);
                    }
                    else if (b0 == 0x0F && insnLen == 6 && moduleBytes[curOffset + 1] is >= 0x80 and <= 0x8F)
                    {
                        var rel = BinaryPrimitives.ReadInt32LittleEndian(moduleBytes[(curOffset + 2)..]);
                        var dst = unchecked(cur + 6UL + (ulong)rel);
                        if (dst > sw.SwitchJumpVa && dst < sw.DefaultTargetVa)
                            worklist.Push(dst);
                    }
                    else if (b0 is 0xC3 or 0xCC)
                    {
                        break;
                    }

                    cur += (ulong)insnLen;
                }
            }

            foreach (var callee in caseCalls)
            {
                if (!seenOpcodes.TryGetValue(callee, out var set))
                {
                    set = [];
                    seenOpcodes[callee] = set;
                }

                set.Add(opcode);
            }
        }

        foreach (var (callee, set) in seenOpcodes)
        {
            var sorted = new List<ushort>(set);
            sorted.Sort();
            handlerToOpcodes[callee] = sorted;
        }

        return handlerToOpcodes.Count > 0;
    }

    /// <summary>解析 ZoneDown 虚表分发表，建立“下行操作码 -> 虚表字节偏移”映射。</summary>
    public static bool TryParseZoneDownOpcodeSlots(
        ReadOnlySpan<byte> textBytes,
        int textRva,
        int entryOffset,
        out Dictionary<ushort, int> opcodeToSlot,
        out string error)
    {
        opcodeToSlot = [];
        error = string.Empty;
        if (entryOffset < 0 || entryOffset > textBytes.Length - 56)
        {
            error = "zonedown_header_oob";
            return false;
        }

        if (!textBytes.Slice(entryOffset + 8, 5).SequenceEqual<byte>([0x41, 0x0F, 0xB7, 0x42, 0x02]))
        {
            error = "zonedown_dispatch_layout_changed";
            return false;
        }

        var cursor = entryOffset + 13;
        int minimum;
        if (textBytes[cursor] == 0x83 && textBytes[cursor + 1] == 0xC0)
        {
            minimum = -unchecked((sbyte)textBytes[cursor + 2]);
            cursor += 3;
        }
        else if (textBytes[cursor] == 0x83 && textBytes[cursor + 1] == 0xE8)
        {
            minimum = unchecked((sbyte)textBytes[cursor + 2]);
            cursor += 3;
        }
        else if (textBytes[cursor] == 0x05)
        {
            minimum = -BinaryPrimitives.ReadInt32LittleEndian(textBytes[(cursor + 1)..]);
            cursor += 5;
        }
        else if (textBytes[cursor] == 0x2D)
        {
            minimum = BinaryPrimitives.ReadInt32LittleEndian(textBytes[(cursor + 1)..]);
            cursor += 5;
        }
        else if (textBytes[cursor] == 0x81 && textBytes[cursor + 1] == 0xC0)
        {
            minimum = -BinaryPrimitives.ReadInt32LittleEndian(textBytes[(cursor + 2)..]);
            cursor += 6;
        }
        else if (textBytes[cursor] == 0x81 && textBytes[cursor + 1] == 0xE8)
        {
            minimum = BinaryPrimitives.ReadInt32LittleEndian(textBytes[(cursor + 2)..]);
            cursor += 6;
        }
        else
        {
            error = "zonedown_dispatch_layout_changed";
            return false;
        }

        if (cursor + 36 > textBytes.Length)
        {
            error = "zonedown_header_oob";
            return false;
        }

        int last;
        if (textBytes[cursor] == 0x3D)
        {
            last = BinaryPrimitives.ReadInt32LittleEndian(textBytes[(cursor + 1)..]);
            cursor += 5;
        }
        else if (textBytes[cursor] == 0x81 && textBytes[cursor + 1] == 0xF8)
        {
            last = BinaryPrimitives.ReadInt32LittleEndian(textBytes[(cursor + 2)..]);
            cursor += 6;
        }
        else
        {
            error = "zonedown_dispatch_layout_changed";
            return false;
        }

        int defaultCase;
        if (textBytes[cursor] == 0x0F && textBytes[cursor + 1] == 0x87)
        {
            defaultCase = unchecked(cursor + 6 + BinaryPrimitives.ReadInt32LittleEndian(textBytes[(cursor + 2)..]));
            cursor += 6;
        }
        else if (textBytes[cursor] == 0x77)
        {
            defaultCase = unchecked(cursor + 2 + unchecked((sbyte)textBytes[cursor + 1]));
            cursor += 2;
        }
        else
        {
            error = "zonedown_dispatch_layout_changed";
            return false;
        }

        if (cursor + 23 > textBytes.Length ||
            !textBytes.Slice(cursor, 3).SequenceEqual<byte>([0x4C, 0x8D, 0x1D]) ||
            !textBytes.Slice(cursor + 7, 6).SequenceEqual<byte>([0x48, 0x98, 0x45, 0x8B, 0x8C, 0x83]) ||
            !textBytes.Slice(cursor + 17, 6).SequenceEqual<byte>([0x4D, 0x03, 0xCB, 0x41, 0xFF, 0xE1]))
        {
            error = "zonedown_dispatch_layout_changed";
            return false;
        }

        var imageBaseRel = BinaryPrimitives.ReadInt32LittleEndian(textBytes[(cursor + 3)..]);
        if (minimum <= 0 || last < 0 || last > ushort.MaxValue - minimum ||
            (long)textRva + cursor + 7 + imageBaseRel != 0)
        {
            error = "zonedown_range_or_base_invalid";
            return false;
        }

        if ((uint)defaultCase >= (uint)textBytes.Length || textBytes[defaultCase] != 0xC3)
        {
            error = "zonedown_default_case_invalid";
            return false;
        }

        var tableOffset = unchecked(BinaryPrimitives.ReadInt32LittleEndian(textBytes[(cursor + 13)..]) - textRva);
        var tableBytes = (long)(last + 1) * 4;
        if (tableOffset < 0 || tableBytes <= 0 || tableOffset + tableBytes > textBytes.Length)
        {
            error = "zonedown_table_oob";
            return false;
        }

        var seenSlots = new HashSet<int>(last + 1);
        var targets = textBytes.Slice(tableOffset, (int)tableBytes);
        for (var i = 0; i <= last; i++)
        {
            var target = unchecked(BinaryPrimitives.ReadInt32LittleEndian(targets[(i * 4)..]) - textRva);
            if (target == defaultCase)
                continue;

            if (target < 0 || target > textBytes.Length - 11)
            {
                error = "zonedown_branch_oob";
                return false;
            }

            var branch = textBytes.Slice(target, 11);
            if (!branch[..9].SequenceEqual<byte>([0x48, 0x8B, 0x01, 0x4D, 0x8D, 0x4A, 0x10, 0x48, 0xFF]))
            {
                error = "zonedown_branch_layout_changed";
                return false;
            }

            int slot;
            if (branch[9] == 0x60)
            {
                slot = unchecked((sbyte)branch[10]);
            }
            else if (branch[9] == 0xA0)
            {
                if (target > textBytes.Length - 14)
                {
                    error = "zonedown_branch_disp32_oob";
                    return false;
                }

                slot = BinaryPrimitives.ReadInt32LittleEndian(textBytes[(target + 10)..]);
            }
            else
            {
                error = "zonedown_branch_jump_unknown";
                return false;
            }

            if (slot < 0x10 || (slot - 0x10) % 8 != 0)
            {
                error = "zonedown_slot_unaligned";
                return false;
            }

            if (!seenSlots.Add(slot))
            {
                error = "zonedown_slot_duplicate";
                return false;
            }

            opcodeToSlot[checked((ushort)(minimum + i))] = slot;
        }

        if (opcodeToSlot.Count < 700)
        {
            error = $"zonedown_slot_count_low:{opcodeToSlot.Count}";
            return false;
        }

        return true;
    }

    /// <summary>按 ZoneDown 虚表槽位的相对顺序区分共用处理函数的雇员名单包与事件场景包，不依赖绝对槽位偏移。</summary>
    public static bool TryResolveRetainerRelativeDownstream(
        IReadOnlyDictionary<ushort, int> opcodeToSlot,
        ushort eventStart,
        ushort eventFinish,
        ReadOnlySpan<ushort> rosterOpcodes,
        ReadOnlySpan<ushort> eventPlayOpcodes,
        out ushort entry,
        out ushort summary,
        out ushort listScene,
        out ushort menuScene,
        out ushort resultScene,
        out string error)
    {
        entry = 0;
        summary = 0;
        listScene = 0;
        menuScene = 0;
        resultScene = 0;
        error = string.Empty;

        if (!opcodeToSlot.TryGetValue(eventStart, out var startSlot) ||
            !opcodeToSlot.TryGetValue(eventFinish, out var finishSlot) ||
            finishSlot != startSlot + 8)
        {
            error = $"zonedown_event_boundary_mismatch:start=0x{eventStart:X},fin=0x{eventFinish:X}";
            return false;
        }

        if (rosterOpcodes.Length != 2 ||
            !opcodeToSlot.TryGetValue(rosterOpcodes[0], out var rosterSlot0) ||
            !opcodeToSlot.TryGetValue(rosterOpcodes[1], out var rosterSlot1))
        {
            error = "zonedown_roster_slots_missing";
            return false;
        }

        if (rosterSlot1 == rosterSlot0 + 8)
        {
            summary = rosterOpcodes[0];
            entry = rosterOpcodes[1];
        }
        else if (rosterSlot0 == rosterSlot1 + 8)
        {
            summary = rosterOpcodes[1];
            entry = rosterOpcodes[0];
        }
        else
        {
            error = $"zonedown_roster_slots_non_adjacent:0x{rosterSlot0:X}/0x{rosterSlot1:X}";
            return false;
        }

        if (eventPlayOpcodes.Length != 8)
        {
            error = $"zonedown_event_play_count_invalid:{eventPlayOpcodes.Length}";
            return false;
        }

        Span<(int Slot, ushort Opcode)> playSlots = stackalloc (int, ushort)[8];
        for (var i = 0; i < 8; i++)
        {
            var op = eventPlayOpcodes[i];
            if (!opcodeToSlot.TryGetValue(op, out var slot))
            {
                error = $"zonedown_event_play_slot_missing:0x{op:X}";
                return false;
            }

            playSlots[i] = (slot, op);
        }

        for (var i = 1; i < playSlots.Length; i++)
        {
            var current = playSlots[i];
            var j = i - 1;
            while (j >= 0 && playSlots[j].Slot > current.Slot)
            {
                playSlots[j + 1] = playSlots[j];
                j--;
            }

            playSlots[j + 1] = current;
        }

        var baseSlot = playSlots[0].Slot;
        for (var i = 1; i < playSlots.Length; i++)
        {
            if (playSlots[i].Slot != baseSlot + i * 8)
            {
                error = $"zonedown_event_play_slots_discontinuous:base=0x{baseSlot:X},i={i},slot=0x{playSlots[i].Slot:X}";
                return false;
            }
        }

        listScene = playSlots[0].Opcode;
        menuScene = playSlots[1].Opcode;
        resultScene = playSlots[3].Opcode;
        return true;
    }

    /// <summary>
    ///     扫描上行发包函数指令流，匹配相邻的
    ///     <c>mov dword ptr [rsp/rbp+disp], opcode</c> 与 <c>mov qword ptr [rsp/rbp+disp+8], length</c> 指令对。
    /// </summary>
    public static bool TryExtractUpstreamOpcodesByLength(
        ReadOnlySpan<byte> functionBytes,
        out Dictionary<uint, List<ushort>> lengthToOpcodes)
    {
        lengthToOpcodes = [];
        if (functionBytes.Length < 16)
            return false;

        var offset = 0;
        var pendingBase = 0; // 基址寄存器：1 为 rsp，2 为 rbp
        var pendingDisp = 0;
        ushort pendingOpcode = 0;
        var pendingAge = 0;

        while (offset < functionBytes.Length)
        {
            if (!TryGetInstructionLength(functionBytes, offset, out var len))
                break;

            var insn = functionBytes.Slice(offset, len);
            if (TryMatchDwordStackImmStore(insn, out var dwordBase, out var dwordDisp, out var dwordImm))
            {
                if (dwordImm is > 0 and <= ushort.MaxValue)
                {
                    pendingBase = dwordBase;
                    pendingDisp = dwordDisp;
                    pendingOpcode = (ushort)dwordImm;
                    pendingAge = 0;
                }
            }
            else if (pendingOpcode != 0 &&
                     TryMatchQwordStackImmStore(insn, out var qwordBase, out var qwordDisp, out var qwordImm) &&
                     qwordBase == pendingBase &&
                     qwordDisp == pendingDisp + 8 &&
                     qwordImm is >= 16 and <= 0x1000)
            {
                if (!lengthToOpcodes.TryGetValue(qwordImm, out var list))
                {
                    list = [];
                    lengthToOpcodes[qwordImm] = list;
                }

                if (!list.Contains(pendingOpcode))
                    list.Add(pendingOpcode);

                pendingOpcode = 0;
            }
            else if (pendingOpcode != 0)
            {
                pendingAge++;
                if (pendingAge > 8)
                    pendingOpcode = 0;
            }

            // 遇到函数尾部填充 cc / ret 且已提取到结果时停止，避免越界扫入相邻函数
            if (insn[0] == 0xC3 && offset + len < functionBytes.Length && functionBytes[offset + len] == 0xCC)
                break;

            offset += len;
        }

        return lengthToOpcodes.Count > 0;
    }

    private static ulong FollowJumpThunk(
        ReadOnlySpan<byte> moduleBytes,
        ulong imageBase,
        ulong textStartVa,
        ulong textEndVa,
        ulong entryVa)
    {
        var cur = entryVa;
        for (var hop = 0; hop < 2; hop++)
        {
            var p = cur;
            ulong next = 0;
            for (var insnCount = 0; insnCount < 8; insnCount++)
            {
                if (p < textStartVa || p >= textEndVa)
                    return cur;

                var off = (int)(p - imageBase);
                if (!TryGetInstructionLength(moduleBytes, off, out var len))
                    return cur;

                var b0 = moduleBytes[off];
                if (b0 == 0xE9 && len == 5)
                {
                    var rel = BinaryPrimitives.ReadInt32LittleEndian(moduleBytes[(off + 1)..]);
                    next = unchecked(p + 5UL + (ulong)rel);
                    break;
                }

                if (b0 is 0xC3 or 0xCC or 0xE8)
                    return cur;

                p += (ulong)len;
            }

            if (next < textStartVa || next >= textEndVa)
                break;

            cur = next;
        }

        return cur;
    }

    private static bool TryMatchDwordStackImmStore(ReadOnlySpan<byte> insn, out int baseKind, out int disp, out uint imm)
    {
        baseKind = 0;
        disp = 0;
        imm = 0;

        // 编码 C7 44 24 disp8 imm32：mov dword ptr [rsp+disp8], imm32
        if (insn.Length == 8 && insn[0] == 0xC7 && insn[1] == 0x44 && insn[2] == 0x24)
        {
            baseKind = 1;
            disp = (sbyte)insn[3];
            imm = BinaryPrimitives.ReadUInt32LittleEndian(insn[4..]);
            return true;
        }

        // 编码 C7 84 24 disp32 imm32：mov dword ptr [rsp+disp32], imm32
        if (insn.Length == 11 && insn[0] == 0xC7 && insn[1] == 0x84 && insn[2] == 0x24)
        {
            baseKind = 1;
            disp = BinaryPrimitives.ReadInt32LittleEndian(insn[3..]);
            imm = BinaryPrimitives.ReadUInt32LittleEndian(insn[7..]);
            return true;
        }

        // 编码 C7 45 disp8 imm32：mov dword ptr [rbp+disp8], imm32
        if (insn.Length == 7 && insn[0] == 0xC7 && insn[1] == 0x45)
        {
            baseKind = 2;
            disp = (sbyte)insn[2];
            imm = BinaryPrimitives.ReadUInt32LittleEndian(insn[3..]);
            return true;
        }

        // 编码 C7 85 disp32 imm32：mov dword ptr [rbp+disp32], imm32
        if (insn.Length == 10 && insn[0] == 0xC7 && insn[1] == 0x85)
        {
            baseKind = 2;
            disp = BinaryPrimitives.ReadInt32LittleEndian(insn[2..]);
            imm = BinaryPrimitives.ReadUInt32LittleEndian(insn[6..]);
            return true;
        }

        return false;
    }

    private static bool TryMatchQwordStackImmStore(ReadOnlySpan<byte> insn, out int baseKind, out int disp, out uint imm)
    {
        baseKind = 0;
        disp = 0;
        imm = 0;

        // 编码 48 C7 44 24 disp8 imm32：mov qword ptr [rsp+disp8], imm32
        if (insn.Length == 9 && insn[0] == 0x48 && insn[1] == 0xC7 && insn[2] == 0x44 && insn[3] == 0x24)
        {
            baseKind = 1;
            disp = (sbyte)insn[4];
            imm = BinaryPrimitives.ReadUInt32LittleEndian(insn[5..]);
            return true;
        }

        // 编码 48 C7 84 24 disp32 imm32：mov qword ptr [rsp+disp32], imm32
        if (insn.Length == 12 && insn[0] == 0x48 && insn[1] == 0xC7 && insn[2] == 0x84 && insn[3] == 0x24)
        {
            baseKind = 1;
            disp = BinaryPrimitives.ReadInt32LittleEndian(insn[4..]);
            imm = BinaryPrimitives.ReadUInt32LittleEndian(insn[8..]);
            return true;
        }

        // 编码 48 C7 45 disp8 imm32：mov qword ptr [rbp+disp8], imm32
        if (insn.Length == 8 && insn[0] == 0x48 && insn[1] == 0xC7 && insn[2] == 0x45)
        {
            baseKind = 2;
            disp = (sbyte)insn[3];
            imm = BinaryPrimitives.ReadUInt32LittleEndian(insn[4..]);
            return true;
        }

        // 编码 48 C7 85 disp32 imm32：mov qword ptr [rbp+disp32], imm32
        if (insn.Length == 11 && insn[0] == 0x48 && insn[1] == 0xC7 && insn[2] == 0x85)
        {
            baseKind = 2;
            disp = BinaryPrimitives.ReadInt32LittleEndian(insn[3..]);
            imm = BinaryPrimitives.ReadUInt32LittleEndian(insn[7..]);
            return true;
        }

        return false;
    }

    /// <summary>轻量级 x64 指令长度解码器，仅用于指令边界推进。</summary>
    public static bool TryGetInstructionLength(ReadOnlySpan<byte> code, int offset, out int length)
    {
        length = 0;
        if ((uint)offset >= (uint)code.Length)
            return false;

        var start = offset;
        var maxEnd = Math.Min(code.Length, start + 15);
        var p = start;
        var has66 = false;
        var has67 = false;
        var rexW = false;

        // 1. 传统前缀
        while (p < maxEnd)
        {
            var b = code[p];
            if (b is 0xF0 or 0xF2 or 0xF3 or 0x2E or 0x36 or 0x3E or 0x26 or 0x64 or 0x65)
            {
                p++;
            }
            else if (b == 0x66)
            {
                has66 = true;
                p++;
            }
            else if (b == 0x67)
            {
                has67 = true;
                p++;
            }
            else
            {
                break;
            }
        }

        if (p >= maxEnd)
            return false;

        // 2. VEX / EVEX 前缀
        var first = code[p];
        if (first == 0xC5 && p + 2 < maxEnd && (code[p + 1] & 0xC0) == 0xC0)
        {
            p += 2;
            if (p >= maxEnd)
                return false;
            var op = code[p++];
            if (op == 0x77)
                return FinishFixed(ref p, start, maxEnd, 0, out length);
            return FinishModRm(code, ref p, start, maxEnd, NeedsVex2ByteImm8(op) ? 1 : 0, out length);
        }

        if (first == 0xC4 && p + 3 < maxEnd && (code[p + 1] & 0xC0) == 0xC0)
        {
            var map = code[p + 1] & 0x1F;
            p += 3;
            if (p >= maxEnd)
                return false;
            var op = code[p++];
            if (map == 1 && op == 0x77)
                return FinishFixed(ref p, start, maxEnd, 0, out length);
            var imm = map == 3 ? 1 : (map == 1 && NeedsVex2ByteImm8(op) ? 1 : 0);
            return FinishModRm(code, ref p, start, maxEnd, imm, out length);
        }

        if (first == 0x62 && p + 4 < maxEnd && (code[p + 1] & 0x0C) == 0)
        {
            var map = code[p + 1] & 0x03;
            p += 4;
            if (p >= maxEnd)
                return false;
            var op = code[p++];
            var imm = map == 3 ? 1 : (map == 1 && NeedsVex2ByteImm8(op) ? 1 : 0);
            return FinishModRm(code, ref p, start, maxEnd, imm, out length);
        }

        // 3. REX 前缀
        if (first is >= 0x40 and <= 0x4F)
        {
            rexW = (first & 0x08) != 0;
            p++;
            if (p >= maxEnd)
                return false;
        }

        var opcode = code[p++];
        var immSize = has66 && !rexW ? 2 : 4;

        // 4. 0F 双字节 / 三字节操作码
        if (opcode == 0x0F)
        {
            if (p >= maxEnd)
                return false;
            var op2 = code[p++];

            if (op2 == 0x38)
            {
                if (p >= maxEnd)
                    return false;
                p++; // 三字节操作码第 3 字节
                return FinishModRm(code, ref p, start, maxEnd, 0, out length);
            }

            if (op2 == 0x3A)
            {
                if (p >= maxEnd)
                    return false;
                p++; // 三字节操作码第 3 字节
                return FinishModRm(code, ref p, start, maxEnd, 1, out length);
            }

            // 条件跳转（Jcc rel32）
            if (op2 is >= 0x80 and <= 0x8F)
                return FinishFixed(ref p, start, maxEnd, 4, out length);

            // 无 ModRM 的双字节指令
            if (op2 is 0x05 or 0x07 or 0x08 or 0x09 or 0x0B or 0x30 or 0x31 or 0x32 or 0x33 or 0x34 or 0x35 or 0x77 or 0xA0 or 0xA1 or 0xA2 or 0xA8 or 0xA9 or 0xAA or (>= 0xC8 and <= 0xCF))
                return FinishFixed(ref p, start, maxEnd, 0, out length);

            var op2Imm = op2 is 0x70 or 0x71 or 0x72 or 0x73 or 0xA4 or 0xAC or 0xBA or 0xC2 or 0xC4 or 0xC5 or 0xC6 ? 1 : 0;
            return FinishModRm(code, ref p, start, maxEnd, op2Imm, out length);
        }

        // 5. 单字节操作码分类
        switch (opcode)
        {
            // 无操作数 / 隐含寄存器
            case >= 0x50 and <= 0x5F:
            case 0x90:
            case >= 0x91 and <= 0x9F:
            case 0xA4 or 0xA5 or 0xA6 or 0xA7 or 0xAA or 0xAB or 0xAC or 0xAD or 0xAE or 0xAF:
            case 0xC3 or 0xC9 or 0xCB or 0xCC or 0xCE or 0xCF:
            case 0xD7 or 0xEC or 0xED or 0xEE or 0xEF:
            case 0xF1 or 0xF4 or 0xF5 or 0xF8 or 0xF9 or 0xFA or 0xFB or 0xFC or 0xFD:
                return FinishFixed(ref p, start, maxEnd, 0, out length);

            // 1 字节立即数或短跳转
            case 0x04 or 0x0C or 0x14 or 0x1C or 0x24 or 0x2C or 0x34 or 0x3C:
            case 0x6A or 0xA8 or 0xCD or 0xE0 or 0xE1 or 0xE2 or 0xE3 or 0xE4 or 0xE5 or 0xE6 or 0xE7 or 0xEB:
            case >= 0x70 and <= 0x7F:
            case >= 0xB0 and <= 0xB7:
                return FinishFixed(ref p, start, maxEnd, 1, out length);

            // 2 字节立即数
            case 0xC2 or 0xCA:
                return FinishFixed(ref p, start, maxEnd, 2, out length);

            // enter imm16, imm8（3 字节立即数）
            case 0xC8:
                return FinishFixed(ref p, start, maxEnd, 3, out length);

            // 2/4 字节立即数
            case 0x05 or 0x0D or 0x15 or 0x1D or 0x25 or 0x2D or 0x35 or 0x3D or 0x68 or 0xA9:
                return FinishFixed(ref p, start, maxEnd, immSize, out length);

            // 相对 32 位调用或跳转（call/jmp rel32）
            case 0xE8 or 0xE9:
                return FinishFixed(ref p, start, maxEnd, 4, out length);

            // mov r, imm (64 位下 REX.W 为 8 字节)
            case >= 0xB8 and <= 0xBF:
                return FinishFixed(ref p, start, maxEnd, rexW ? 8 : immSize, out length);

            // mov moffs (64 位下默认 8 字节，67 前缀为 4 字节)
            case 0xA0 or 0xA1 or 0xA2 or 0xA3:
                return FinishFixed(ref p, start, maxEnd, has67 ? 4 : 8, out length);

            // ModRM 与 1 字节立即数
            case 0x6B or 0x80 or 0x83 or 0xC0 or 0xC1 or 0xC6:
                return FinishModRm(code, ref p, start, maxEnd, 1, out length);

            // ModRM 与 2/4 字节立即数
            case 0x69 or 0x81 or 0xC7:
                return FinishModRm(code, ref p, start, maxEnd, immSize, out length);

            // Group 3 (F6: reg 0/1 有 imm8；F7: reg 0/1 有 imm16/32)
            case 0xF6:
                if (p >= maxEnd)
                    return false;
                return FinishModRm(code, ref p, start, maxEnd, ((code[p] >> 3) & 7) <= 1 ? 1 : 0, out length);

            case 0xF7:
                if (p >= maxEnd)
                    return false;
                return FinishModRm(code, ref p, start, maxEnd, ((code[p] >> 3) & 7) <= 1 ? immSize : 0, out length);

            // 其余标准 ModRM 指令
            default:
                return FinishModRm(code, ref p, start, maxEnd, 0, out length);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool NeedsVex2ByteImm8(byte op) =>
        op is 0x70 or 0x71 or 0x72 or 0x73 or 0xC2 or 0xC4 or 0xC5 or 0xC6;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool FinishFixed(ref int p, int start, int maxEnd, int immBytes, out int length)
    {
        p += immBytes;
        if (p > maxEnd)
        {
            length = 0;
            return false;
        }

        length = p - start;
        return length > 0;
    }

    private static bool FinishModRm(ReadOnlySpan<byte> code, ref int p, int start, int maxEnd, int immBytes, out int length)
    {
        if (p >= maxEnd)
        {
            length = 0;
            return false;
        }

        var modrm = code[p++];
        var mod = modrm >> 6;
        var rm = modrm & 7;

        if (mod != 3)
        {
            if (rm == 4)
            {
                if (p >= maxEnd)
                {
                    length = 0;
                    return false;
                }

                var sib = code[p++];
                var sibBase = sib & 7;
                if (mod == 0 && sibBase == 5)
                    p += 4;
            }
            else if (mod == 0 && rm == 5)
            {
                p += 4;
            }

            if (mod == 1)
                p += 1;
            else if (mod == 2)
                p += 4;
        }

        p += immBytes;
        if (p > maxEnd)
        {
            length = 0;
            return false;
        }

        length = p - start;
        return length > 0;
    }
}
