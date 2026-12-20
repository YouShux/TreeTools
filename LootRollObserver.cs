using System.Buffers.Binary;
using OmenTools.Dalamud;
using OmenTools.OmenService;

namespace TreeTools;

/// <summary>只读复制战利品更新、选择和结算字段。</summary>
public sealed class LootRollObserver : IDisposable
{
    private readonly Action<LootRollNotice> callback;
    private readonly LootOpcodeSet opcodes;
    private int active;

    /// <param name="callback">接收已复制的托管字段，不得保留原生数据。</param>
    public LootRollObserver(Action<LootRollNotice> callback)
    {
        this.callback = callback;
        opcodes = ZoneOpcodeResolver.Loot;
        if (!opcodes.IsComplete)
        {
            active = 0;
            return;
        }

        active = 1;
        if (!GamePacketManager.Instance().RegPostReceivePacket(OnPacket))
        {
            active = 0;
            throw new InvalidOperationException("Loot observation registration failed.");
        }
    }

    public bool IsSupported => Volatile.Read(ref active) != 0;

    /// <summary>立即停止观察并解绑接收回调，不向游戏发送任何请求。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref active, 0) != 0)
            GamePacketManager.Instance().Unreg(OnPacket);
    }

    private void OnPacket(int opcode, nint packet)
    {
        if (!IsSupported || opcode is <= 0 or > ushort.MaxValue)
            return;

        var op = (ushort)opcode;
        int required;
        if (op == opcodes.LootItem)
            required = LOOT_ITEM_EXTENDED_LENGTH;
        else if (op == opcodes.LootRollResult)
            required = 10;
        else if (op == opcodes.LootMessage)
            required = 24;
        else if (op == opcodes.LootSlotAwarded)
            required = 12;
        else if (opcodes.IsActorControl(op))
            required = 16;
        else
            return;

        if (!DownstreamIPC.TryReadPayload(packet, opcode, required, out var data))
            return;

        try
        {
            if (TryDecodePayload(op, data, opcodes, DateTimeOffset.UtcNow, out var notice) && IsSupported)
                callback(notice);
        }
        catch (Exception ex)
        {
            DLog.Debug("Failed to decode loot roll packet", ex);
        }
    }

    /// <summary>
    ///     解析已剥离 IPC 头的战利品下行封包负载。
    ///     布局依据国服 2026.11.25 客户端原生函数 <c>sub_140C3A2A0</c>、<c>sub_140C3A620</c>、
    ///     <c>sub_140C3A4D0</c>、<c>sub_140855BB0</c> 与 <c>sub_140B37860</c>（case 95/96）。
    /// </summary>
    public static bool TryDecodePayload(
        ushort opcode,
        ReadOnlySpan<byte> data,
        LootOpcodeSet opcodes,
        DateTimeOffset time,
        out LootRollNotice notice)
    {
        notice = new LootRollNotice { Time = time };

        if (opcode == opcodes.LootItem)
        {
            if (data.Length < 30)
                return false;

            var isPresent = data[0x1D] != 0;
            if (!isPresent)
            {
                notice = notice with
                {
                    Kind = LootRollNoticeKind.Removed,
                    ChestID = BinaryPrimitives.ReadUInt32LittleEndian(data),
                    ChestItemIndex = data[0x1A],
                    ItemID = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]),
                    Count = BinaryPrimitives.ReadUInt16LittleEndian(data[0x18..]),
                    State = data[0x1B],
                    RollResult = data[0x1C]
                };
                return true;
            }

            // 原生 sub_140C3A2A0 在 data[0x1C] == 6 (RollResult.Awarded) 时直接跳过 SetSlot，不写入战利品列表
            var rollResult = data[0x1C];
            if (rollResult == LOOT_ROLL_RESULT_AWARDED)
                return false;

            var rollValue = data.Length >= LOOT_ITEM_EXTENDED_LENGTH ? data[0x20] : (byte)0;
            var flags = data.Length >= LOOT_ITEM_EXTENDED_LENGTH
                ? BinaryPrimitives.ReadUInt32LittleEndian(data[0x28..])
                : 0u;

            notice = notice with
            {
                Kind = LootRollNoticeKind.Item,
                ChestID = BinaryPrimitives.ReadUInt32LittleEndian(data),
                ChestItemIndex = data[0x1A],
                ItemID = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]),
                Count = BinaryPrimitives.ReadUInt16LittleEndian(data[0x18..]),
                State = data[0x1B],
                RollResult = rollResult,
                Value = rollValue,
                Flags = flags,
                IsPersonal = (flags & PERSONAL_LOOT_ITEM_FLAG) != 0
            };
            return true;
        }

        if (opcode == opcodes.LootRollResult)
        {
            if (data.Length < 10)
                return false;

            notice = notice with
            {
                Kind = LootRollNoticeKind.Result,
                ChestID = BinaryPrimitives.ReadUInt32LittleEndian(data),
                ChestItemIndex = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]),
                Code = data[8],
                Value = data[9]
            };
            return true;
        }

        if (opcode == opcodes.LootSlotAwarded)
        {
            if (data.Length < 12)
                return false;

            notice = notice with
            {
                Kind = LootRollNoticeKind.SlotAward,
                ChestID = BinaryPrimitives.ReadUInt32LittleEndian(data),
                ChestItemIndex = data[4],
                ActorID = BinaryPrimitives.ReadUInt32LittleEndian(data[8..])
            };
            return true;
        }

        if (opcode == opcodes.LootMessage)
        {
            if (data.Length < 16)
                return false;

            var type = BinaryPrimitives.ReadUInt16LittleEndian(data);
            if (type is not (0 or 1 or 3 or 7))
                return false;

            var shortForm = type is 3 or 7;
            if (!shortForm && data.Length < 24)
                return false;

            var isAward = type is 1 or 3;
            var countOffset = shortForm ? 0x0C : 0x14;
            // 原生 sub_140855BB0 中 case 1/3 按 u16 读取数量，case 0/7 按 u32 读取数量
            uint count = isAward
                ? BinaryPrimitives.ReadUInt16LittleEndian(data[countOffset..])
                : BinaryPrimitives.ReadUInt32LittleEndian(data[countOffset..]);

            notice = notice with
            {
                Kind = type switch
                {
                    0 => LootRollNoticeKind.Score,
                    7 => LootRollNoticeKind.Choice,
                    _ => LootRollNoticeKind.Award
                },
                ActorID = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]),
                ItemID = BinaryPrimitives.ReadUInt32LittleEndian(data[(shortForm ? 8 : 0x10)..]),
                Count = count,
                Code = type == 0 ? data[8] : 0u,
                Value = type == 0 ? data[0x0C] : 0
            };
            return true;
        }

        if (opcodes.IsActorControl(opcode))
        {
            if (data.Length < 16)
                return false;

            var category = BinaryPrimitives.ReadUInt16LittleEndian(data);
            if (category is not (95 or 96))
                return false;

            notice = notice with
            {
                Kind = LootRollNoticeKind.Assignment,
                ChestID = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]),
                ChestItemIndex = BinaryPrimitives.ReadUInt32LittleEndian(data[8..]),
                State = BinaryPrimitives.ReadUInt32LittleEndian(data[0x0C..]),
                Code = category
            };
            return true;
        }

        return false;
    }

    /// <summary>
    ///     <c>LOOT_ITEM</c>（<c>+0x28</c>）与 <c>LootItem</c>（<c>+0x40</c>）中的个人领取标志位。
    ///     国服 2026.11.25 客户端 <c>sub_140C38F40</c> 与 <c>sub_141020690</c> 对 <c>(flags &amp; 4) != 0</c> 走个人领取界面逻辑。
    /// </summary>
    public const uint PERSONAL_LOOT_ITEM_FLAG = 0x04;

    /// <summary>原生 <c>LootItem</c> 结构体中标志位字段偏移（结构体总长 0x44 字节）。</summary>
    public const int LOOT_ITEM_FLAGS_OFFSET = 0x40;

    /// <summary>原生 <c>LootItem</c> 结构体总字节数（<c>sub_140C38F40</c> 按 17 个 DWORD = 68 字节步进）。</summary>
    public const int LOOT_ITEM_STRUCT_SIZE = 0x44;

    private const int LOOT_ITEM_EXTENDED_LENGTH = 0x2C;
    private const byte LOOT_ROLL_RESULT_AWARDED = 6;
}

/// <summary>战利品观察中已验证的消息类别。</summary>
public enum LootRollNoticeKind
{
    /// <summary>增加或刷新一份带有宝箱及箱内序号的掉落。</summary>
    Item,
    /// <summary>本人选择的成功或失败回执。</summary>
    Result,
    /// <summary>某位玩家已选择，尚不公开其具体选择。</summary>
    Choice,
    /// <summary>公开的需求或贪婪点数。</summary>
    Score,
    /// <summary>正式获得或分配消息（按物品 ID 与数量匹配）。</summary>
    Award,
    /// <summary>服务器按宝箱与箱内槽位序号下发的精确归属结算消息。</summary>
    SlotAward,
    /// <summary>服务器取消该宝箱的掉落记录。</summary>
    Removed,
    /// <summary>带有物品实例键的本地分配权限变化。</summary>
    Assignment
}

/// <summary>已从原生回调复制的战利品标量，不包含原生指针。</summary>
public readonly record struct LootRollNotice
{
    public DateTimeOffset Time { get; init; }
    public LootRollNoticeKind Kind { get; init; }
    /// <summary>消息明确提供的宝箱对象 ID，未提供时为零。</summary>
    public uint ChestID { get; init; }
    /// <summary>消息明确提供的箱内物品序号。</summary>
    public uint ChestItemIndex { get; init; }
    /// <summary>物品数据行 ID，未提供时为零。</summary>
    public uint ItemID { get; init; }
    public uint Count { get; init; }
    public uint ActorID { get; init; }
    /// <summary>日志消息提供的玩家名称，无法提供实体 ID 时使用。</summary>
    public string? ActorName { get; init; }
    public uint ActorWorldID { get; init; }
    /// <summary>当前类别对应的选择、回执或权限代码。</summary>
    public uint Code { get; init; }
    /// <summary>公开点数或本人的回执点数。</summary>
    public int Value { get; init; }
    /// <summary>服务器提供的本地 Roll 状态值。</summary>
    public uint State { get; init; }
    /// <summary>服务器在 <c>LOOT_ITEM</c> 中提供的本地 Roll 结果值。</summary>
    public uint RollResult { get; init; }
    /// <summary>服务器在 <c>LOOT_ITEM</c>（<c>+0x28</c>）提供的标志位。</summary>
    public uint Flags { get; init; }
    /// <summary>是否为仅限本人领取/掷骰的个人战利品。</summary>
    public bool IsPersonal { get; init; }
}
