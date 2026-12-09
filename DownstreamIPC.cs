using FFXIVClientStructs.FFXIV.Client.Game.Network;

namespace TreeTools;

public static unsafe class DownstreamIPC
{
    // 国服 2026.11.25 客户端 sub_141D6C6C0 为 Zone 下行 IPC 分配固定 0x3BD8 字节缓冲区（前 16 字节为 ServerIpcSegmentHeader）。
    // OmenTools 回调传入 packet = a3 - 16 的历史偏移约定，packet + 0 位于堆缓冲区之前，禁止按长度头解引用。
    public const int MAX_PAYLOAD_LENGTH = 0x3BD8 - 16;

    /// <summary>从 Omen 的下行封包回调校验 IPC 头并切出指定长度有效负载，结果仅在回调期间有效。</summary>
    public static bool TryReadPayload(nint packet, int opcode, int length, out ReadOnlySpan<byte> payload)
    {
        payload = default;
        const int SEGMENT_HEADER_SIZE = 16;
        if ((ulong)packet is < 0x10000 or > 0x7FFFFFFFFFFF ||
            opcode is <= 0 or > ushort.MaxValue ||
            (uint)length > MAX_PAYLOAD_LENGTH)
            return false;

        var header = (ServerIpcSegmentHeader*)((byte*)packet + SEGMENT_HEADER_SIZE);
        if (header->Magic != 0x14 || header->OpCode != opcode) return false;

        var headerSize = SEGMENT_HEADER_SIZE + sizeof(ServerIpcSegmentHeader);
        payload = new ReadOnlySpan<byte>((byte*)packet + headerSize, length);
        return true;
    }
}
