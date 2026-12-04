using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FFXIVClientStructs.Expansion;
using FFXIVClientStructs.Expansion.Interop.Generated;
using InteropGenerator.Runtime;

namespace TreeTools;

public sealed partial class Runtime
{
    private readonly Lock expansionLock      = new();
    private Address[]     expansionAddresses = [];

    private void InitializeExpansion(nint moduleCopyPointer)
    {
        string[] unresolved;

        lock (expansionLock)
        {
            var collector = new ExpansionResolver();
            Addresses.Register(collector);
            var collected = collector.Addresses.ToArray();
            collector.Reset();

            expansionAddresses = collected;
            ExpansionAddressScanner.Resolve(collected, moduleCopyPointer);

            unresolved = collected.Where(static address => address.Value == 0)
                                  .Select(static address => address.Name)
                                  .ToArray();
        }

        if (unresolved.Length > 0)
            PluginLog.Error($"[FFXIVClientStructs.Expansion] 无法解析下列地址。\n{string.Join('\n', unresolved)}");
    }

    private void UninitializeExpansion()
    {
        lock (expansionLock)
        {
            foreach (var address in expansionAddresses)
                address.Value = 0;

            expansionAddresses = [];
        }
    }

    /// <summary>在适配层接管 FFXIVClientStructs.Expansion 批量签名扫描：抽样稀有字节对 65536 桶 + 非托管 ulong 掩码并行早停。</summary>
    private static unsafe class ExpansionAddressScanner
    {
        public static void Resolve
        (
            Address[] addresses,
            nint      moduleCopyPointer
        )
        {
            var module = Process.GetCurrentProcess().MainModule ??
                         throw new InvalidOperationException("[FFXIVClientStructs.Expansion] 无法访问进程模块");

            var baseAddress = module.BaseAddress;
            var targetSpace = moduleCopyPointer == 0 ?
                                  baseAddress :
                                  moduleCopyPointer;
            var targetLength = module.ModuleMemorySize;

            if (!TryLocateTextSection(baseAddress, targetLength, out var textSectionOffset, out var textSectionSize))
                return;

            var maxReadableLength = targetLength - textSectionOffset;
            var effectiveTextSize = Math.Min(textSectionSize, maxReadableLength);

            if (textSectionOffset <= 0 || effectiveTextSize < 2)
                return;

            var remainingAddresses = addresses.Where(static address => address.Value == 0).ToArray();
            var remainingCount     = remainingAddresses.Length;

            if (remainingCount == 0)
                return;

            var totalUlongWords = 0;

            for (var i = 0; i < remainingCount; i++)
            {
                var address = remainingAddresses[i];

                if (address.Bytes.Length == address.Mask.Length)
                    totalUlongWords += address.Bytes.Length;
            }

            if (totalUlongWords == 0)
                return;

            var textPointer = (byte*)targetSpace + textSectionOffset;
            var selections  = new PatternSelection[remainingCount];

            // 65536 槽频次表、桶计数与扁平桶索引均走非托管内存，避免扫描期间触发 LOH 分配。
            nint*               addressValues   = null;
            int*                pairFrequencies = null;
            int*                bucketCounts    = null;
            BucketSpan*         bucketSpans     = null;
            ulong*              patternData     = null;
            BucketAddressEntry* flatEntries     = null;

            try
            {
                addressValues   = (nint*)NativeMemory.AllocZeroed((nuint)remainingCount * (nuint)sizeof(nint));
                pairFrequencies = (int*)NativeMemory.AllocZeroed(PAIR_BUCKET_COUNT * (nuint)sizeof(int));
                bucketCounts    = (int*)NativeMemory.AllocZeroed(PAIR_BUCKET_COUNT * (nuint)sizeof(int));
                bucketSpans     = (BucketSpan*)NativeMemory.AllocZeroed(PAIR_BUCKET_COUNT * (nuint)sizeof(BucketSpan));
                patternData     = (ulong*)NativeMemory.Alloc((nuint)totalUlongWords * 2 * sizeof(ulong));

                SamplePairFrequencies(textPointer, effectiveTextSize, pairFrequencies);

                var dataCursor      = 0;
                var totalEntryCount = 0;
                var activeCount     = 0;

                for (var i = 0; i < remainingCount; i++)
                {
                    var address = remainingAddresses[i];
                    var words   = address.Bytes.Length;

                    if (words == 0 || words != address.Mask.Length)
                    {
                        selections[i] = PatternSelection.Invalid;
                        continue;
                    }

                    var (pair, anchorOffset) = SelectRarePairAnchor(address, pairFrequencies);

                    if (anchorOffset < 0)
                    {
                        selections[i] = PatternSelection.Invalid;
                        continue;
                    }

                    // 预先对签名字节应用掩码，热循环内只需对目标内存做一次按位与。
                    for (var wordIndex = 0; wordIndex < words; wordIndex++)
                    {
                        var mask = address.Mask[wordIndex];
                        patternData[dataCursor + wordIndex]         = address.Bytes[wordIndex] & mask;
                        patternData[dataCursor + words + wordIndex] = mask;
                    }

                    selections[i] = new PatternSelection
                    {
                        Pair         = pair,
                        AnchorOffset = anchorOffset,
                        DataOffset   = dataCursor
                    };

                    dataCursor += words * 2;
                    activeCount++;

                    if (pair >= 0)
                    {
                        bucketCounts[pair]++;
                        totalEntryCount++;
                    }
                    else
                    {
                        // 无相邻固定字节时退化为单字节锚点，展开到高字节任意的 256 个桶。
                        var anchorByte = GetByte(address.Bytes, anchorOffset);

                        for (int key = anchorByte; key < PAIR_BUCKET_COUNT; key += SINGLE_BYTE_BUCKET_COUNT)
                        {
                            bucketCounts[key]++;
                            totalEntryCount++;
                        }
                    }
                }

                if (activeCount == 0 || totalEntryCount == 0)
                    return;

                var flatOffset = 0;

                for (var key = 0; key < PAIR_BUCKET_COUNT; key++)
                {
                    var count = bucketCounts[key];

                    if (count == 0)
                        continue;

                    bucketSpans[key] = new BucketSpan
                    {
                        Start  = flatOffset,
                        Length = count
                    };
                    bucketCounts[key] =  flatOffset;
                    flatOffset        += count;
                }

                flatEntries = (BucketAddressEntry*)NativeMemory.Alloc((nuint)totalEntryCount * (nuint)sizeof(BucketAddressEntry));

                for (var i = 0; i < remainingCount; i++)
                {
                    var selection = selections[i];

                    if (selection.AnchorOffset < 0)
                        continue;

                    var address = remainingAddresses[i];
                    var words   = address.Bytes.Length;
                    var basePtr = patternData + selection.DataOffset;

                    var entry = new BucketAddressEntry
                    {
                        ValuePtr       = &addressValues[i],
                        MaskedBytesPtr = basePtr,
                        MaskPtr        = basePtr + words,
                        BytesLen       = words,
                        AnchorOffset   = selection.AnchorOffset,
                        AddressIndex   = i
                    };

                    if (selection.Pair >= 0)
                        flatEntries[bucketCounts[selection.Pair]++] = entry;
                    else
                    {
                        var anchorByte = GetByte(address.Bytes, selection.AnchorOffset);

                        for (int key = anchorByte; key < PAIR_BUCKET_COUNT; key += SINGLE_BYTE_BUCKET_COUNT)
                            flatEntries[bucketCounts[key]++] = entry;
                    }
                }

                var remainingActive = activeCount;
                var scanEnd         = effectiveTextSize - 1;
                var rangeSize       = Math.Max(1, scanEnd / Environment.ProcessorCount);
                var partitioner     = Partitioner.Create(0, scanEnd, rangeSize);

                Parallel.ForEach
                (
                    partitioner,
                    (range, loopState) =>
                    {
                        for (var location = range.Item1; !loopState.IsStopped && location < range.Item2; location++)
                        {
                            var span = bucketSpans[*(ushort*)(textPointer + location)];

                            if (span.Length == 0)
                                continue;

                            var bucket = flatEntries + span.Start;

                            for (var i = 0; i < span.Length; i++)
                            {
                                ref readonly var target = ref bucket[i];

                                if (*target.ValuePtr != 0)
                                    continue;

                                var start = location - target.AnchorOffset;

                                if (start < 0 || (target.BytesLen * sizeof(ulong)) > (maxReadableLength - start))
                                    continue;

                                var targetLocation = (ulong*)(textPointer + start);

                                int count;

                                for (count = 0; count < target.BytesLen; count++)
                                {
                                    if (target.MaskedBytesPtr[count] != (target.MaskPtr[count] & targetLocation[count]))
                                        break;
                                }

                                if (count != target.BytesLen)
                                    continue;

                                var outLocation     = start;
                                var originalAddress = remainingAddresses[target.AddressIndex];

                                foreach (var relativeOffset in originalAddress.RelativeFollowOffsets)
                                {
                                    var offset = *(int*)(textPointer + outLocation + relativeOffset);
                                    outLocation = outLocation + relativeOffset + 4 + offset;
                                }

                                var finalAddress = baseAddress + textSectionOffset + outLocation;

                                if (Interlocked.CompareExchange(ref *target.ValuePtr, finalAddress, 0) == 0)
                                {
                                    if (Interlocked.Decrement(ref remainingActive) == 0)
                                    {
                                        loopState.Stop();
                                        return;
                                    }
                                }
                            }
                        }
                    }
                );

                for (var i = 0; i < remainingCount; i++)
                {
                    var foundAddress = addressValues[i];

                    if (foundAddress != 0)
                        remainingAddresses[i].Value = foundAddress;
                }
            }
            finally
            {
                if (flatEntries != null)
                    NativeMemory.Free(flatEntries);

                if (patternData != null)
                    NativeMemory.Free(patternData);

                if (bucketSpans != null)
                    NativeMemory.Free(bucketSpans);

                if (bucketCounts != null)
                    NativeMemory.Free(bucketCounts);

                if (pairFrequencies != null)
                    NativeMemory.Free(pairFrequencies);

                if (addressValues != null)
                    NativeMemory.Free(addressValues);
            }
        }

        private static bool TryLocateTextSection
        (
            nint    baseAddress,
            int     moduleMemorySize,
            out int textSectionOffset,
            out int textSectionSize
        )
        {
            textSectionOffset = 0;
            textSectionSize   = 0;

            if (baseAddress == 0 || moduleMemorySize < 0x100)
                return false;

            ReadOnlySpan<byte> moduleBytes = new(baseAddress.ToPointer(), moduleMemorySize);

            var ntNewOffset = BitConverter.ToInt32(moduleBytes.Slice(0x3C, 4));

            if (ntNewOffset < 0 || ntNewOffset + 24 > moduleBytes.Length)
                return false;

            var ntHeader         = moduleBytes[ntNewOffset..];
            var numSections      = BitConverter.ToUInt16(ntHeader.Slice(6, 2));
            var optionalSize     = BitConverter.ToUInt16(ntHeader.Slice(20, 2));
            var sectionTableOff  = 24 + optionalSize;

            if (sectionTableOff + (numSections * 40) > ntHeader.Length)
                return false;

            var sectionCursor = ntHeader[sectionTableOff..];

            for (var i = 0; i < numSections; i++)
            {
                var sectionName = BitConverter.ToInt64(sectionCursor);

                if (sectionName == 0x747865742E)
                {
                    textSectionSize   = BitConverter.ToInt32(sectionCursor.Slice(8, 4));
                    textSectionOffset = BitConverter.ToInt32(sectionCursor.Slice(12, 4));
                    return true;
                }

                sectionCursor = sectionCursor[40..];
            }

            return false;
        }

        private static void SamplePairFrequencies
        (
            byte* textPointer,
            int   textSize,
            int*  frequencies
        )
        {
            var last = textSize - 1;

            for (var start = 0; start < last; start += SAMPLE_STRIDE)
            {
                var end = Math.Min(start + SAMPLE_LENGTH, last);

                for (var index = start; index < end; index++)
                    frequencies[*(ushort*)(textPointer + index)]++;
            }
        }

        private static (int Pair, int AnchorOffset) SelectRarePairAnchor
        (
            Address address,
            int*    frequencies
        )
        {
            var totalBytes    = address.Bytes.Length * sizeof(ulong);
            var bestPair      = -1;
            var bestFrequency = int.MaxValue;
            var bestAnchor    = -1;
            var firstFixed    = -1;

            for (var byteIndex = 0; byteIndex < totalBytes; byteIndex++)
            {
                if (GetByte(address.Mask, byteIndex) != 0xFF)
                    continue;

                if (firstFixed < 0)
                    firstFixed = byteIndex;

                if ((byteIndex + 1) >= totalBytes || GetByte(address.Mask, byteIndex + 1) != 0xFF)
                    continue;

                var pair      = GetByte(address.Bytes, byteIndex) | (GetByte(address.Bytes, byteIndex + 1) << 8);
                var frequency = frequencies[pair];

                if (frequency >= bestFrequency)
                    continue;

                bestFrequency = frequency;
                bestPair      = pair;
                bestAnchor    = byteIndex;

                if (frequency == 0)
                    break;
            }

            return bestPair >= 0 ?
                       (bestPair, bestAnchor) :
                       (-1, firstFixed);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static byte GetByte
        (
            ulong[] words,
            int     byteIndex
        ) =>
            (byte)(words[byteIndex >> 3] >> ((byteIndex & 7) << 3));

        private struct BucketAddressEntry
        {
            public nint*  ValuePtr;
            public ulong* MaskedBytesPtr;
            public ulong* MaskPtr;
            public int    BytesLen;
            public int    AnchorOffset;
            public int    AddressIndex;
        }

        private struct BucketSpan
        {
            public int Start;
            public int Length;
        }

        private struct PatternSelection
        {
            public static readonly PatternSelection Invalid = new()
            {
                Pair         = -1,
                AnchorOffset = -1,
                DataOffset   = 0
            };

            public int Pair;
            public int AnchorOffset;
            public int DataOffset;
        }

        #region 常量

        private const int PAIR_BUCKET_COUNT        = 1 << 16;
        private const int SINGLE_BYTE_BUCKET_COUNT = 1 << 8;
        private const int SAMPLE_STRIDE            = 4096;
        private const int SAMPLE_LENGTH            = 64;

        #endregion
    }
}
