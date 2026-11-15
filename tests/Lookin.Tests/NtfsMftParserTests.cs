using System.Buffers.Binary;
using System.Text;
using Lookin.Core.Scanning;
using Xunit;

namespace Lookin.Tests;

public class NtfsMftParserTests
{
    #region 1. ApplyUsaFixup Tests

    [Fact]
    public void ApplyUsaFixup_WithValidRecordAndTwoSectors_AppliesFixupAndRestoresOriginalBytes()
    {
        // 1024 bytes = 2 sectors of 512 bytes
        const int recordSize = 1024;
        const int sectorSize = 512;
        byte[] record = new byte[recordSize];

        ushort usaOffset = 48;
        ushort usaCount = 3; // 1 USN + 2 sector replacements
        ushort updateSequenceNumber = 0x5A5A;
        ushort sector0Replacement = 0x1111;
        ushort sector1Replacement = 0x2222;

        // Write header USA info
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(4, 2), usaOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(6, 2), usaCount);

        // Write USN and USA replacement array
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(usaOffset, 2), updateSequenceNumber);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(usaOffset + 2, 2), sector0Replacement);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(usaOffset + 4, 2), sector1Replacement);

        // Place USN tag at end of sector 0 (offset 510) and sector 1 (offset 1022)
        int sector0End = sectorSize - 2;
        int sector1End = (2 * sectorSize) - 2;
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(sector0End, 2), updateSequenceNumber);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(sector1End, 2), updateSequenceNumber);

        // Execute fixup
        bool success = NtfsMftRecordParser.ApplyUsaFixup(record, sectorSize);

        Assert.True(success);
        Assert.Equal(sector0Replacement, BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(sector0End, 2)));
        Assert.Equal(sector1Replacement, BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(sector1End, 2)));
    }

    [Fact]
    public void ApplyUsaFixup_WhenSectorTagDoesNotMatch_RejectsCorruptedSector()
    {
        const int recordSize = 1024;
        const int sectorSize = 512;
        byte[] record = new byte[recordSize];

        ushort usaOffset = 48;
        ushort usaCount = 3;
        ushort updateSequenceNumber = 0x5A5A;

        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(4, 2), usaOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(6, 2), usaCount);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(usaOffset, 2), updateSequenceNumber);

        // Sector 0 has valid tag, but sector 1 has corrupted tag
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(510, 2), updateSequenceNumber);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(1022, 2), 0xDEAD); // Corrupted!

        bool success = NtfsMftRecordParser.ApplyUsaFixup(record, sectorSize);

        Assert.False(success);
    }

    [Theory]
    [InlineData(40, 512)]  // Buffer length < 48
    [InlineData(1024, 0)]  // Invalid bytesPerSector <= 0
    [InlineData(1024, -1)] // Negative bytesPerSector
    public void ApplyUsaFixup_WithInvalidBufferLengthOrSectorSize_ReturnsFalse(int bufferLength, int bytesPerSector)
    {
        byte[] buffer = new byte[bufferLength > 0 ? bufferLength : 0];
        bool success = NtfsMftRecordParser.ApplyUsaFixup(buffer, bytesPerSector);
        Assert.False(success);
    }

    [Fact]
    public void ApplyUsaFixup_WhenUsaCountLessThanTwoOrExceedsBuffer_ReturnsFalse()
    {
        byte[] buffer = new byte[512];
        // usaCount < 2
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4, 2), 48);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(6, 2), 1);
        Assert.False(NtfsMftRecordParser.ApplyUsaFixup(buffer, 512));

        // usaOffset + usaCount * 2 > buffer.Length
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4, 2), 500);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(6, 2), 10);
        Assert.False(NtfsMftRecordParser.ApplyUsaFixup(buffer, 512));
    }

    #endregion

    #region 2. ParseFileRecordHeader Tests

    [Fact]
    public void ParseFileRecordHeader_WithValidFileRecord_ParsesHeaderFieldsCorrectly()
    {
        byte[] record = new byte[1024];
        Encoding.ASCII.GetBytes("FILE").CopyTo(record, 0);

        ushort seqNum = 7;
        ushort linkCount = 3;
        ushort firstAttrOffset = 56;
        ushort flags = 0x0001; // InUse = true, IsDirectory = false
        uint bytesInUse = 480;
        uint bytesAllocated = 1024;
        ulong baseRecord = 123456UL;
        uint recordNum = 88U;

        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(16, 2), seqNum);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(18, 2), linkCount);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(20, 2), firstAttrOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(22, 2), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(24, 4), bytesInUse);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(28, 4), bytesAllocated);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(32, 8), baseRecord);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(44, 4), recordNum);

        var header = NtfsMftRecordParser.ParseFileRecordHeader(record);

        Assert.Equal("FILE", header.Magic);
        Assert.True(header.IsValidFile);
        Assert.True(header.IsInUse);
        Assert.False(header.IsDirectory);
        Assert.Equal(seqNum, header.SequenceNumber);
        Assert.Equal(linkCount, header.HardLinkCount);
        Assert.Equal(firstAttrOffset, header.FirstAttributeOffset);
        Assert.Equal(bytesInUse, header.BytesInUse);
        Assert.Equal(bytesAllocated, header.BytesAllocated);
        Assert.Equal(baseRecord, header.BaseFileRecordSegment);
        Assert.Equal(recordNum, header.RecordNumber);
    }

    [Fact]
    public void ParseFileRecordHeader_WithDirectoryFlag_SetsIsDirectory()
    {
        byte[] record = new byte[1024];
        Encoding.ASCII.GetBytes("FILE").CopyTo(record, 0);

        // flags = 0x0003 (InUse | IsDirectory)
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(22, 2), 0x0003);

        var header = NtfsMftRecordParser.ParseFileRecordHeader(record);

        Assert.True(header.IsValidFile);
        Assert.True(header.IsInUse);
        Assert.True(header.IsDirectory);
    }

    [Fact]
    public void ParseFileRecordHeader_WithNonFileMagicOrShortBuffer_ReturnsInvalid()
    {
        // Short buffer
        byte[] shortBuf = new byte[32];
        var headerShort = NtfsMftRecordParser.ParseFileRecordHeader(shortBuf);
        Assert.False(headerShort.IsValidFile);
        Assert.Empty(headerShort.Magic);

        // Bad magic (e.g. "BAAD")
        byte[] badMagicBuf = new byte[64];
        Encoding.ASCII.GetBytes("BAAD").CopyTo(badMagicBuf, 0);
        var headerBad = NtfsMftRecordParser.ParseFileRecordHeader(badMagicBuf);
        Assert.Equal("BAAD", headerBad.Magic);
        Assert.False(headerBad.IsValidFile);
    }

    #endregion

    #region 3. DecodeDataRuns Tests

    [Fact]
    public void DecodeDataRuns_WithPositiveDeltaLcn_DecodesConsecutiveRuns()
    {
        // Run 1: lengthBytes = 2, offsetBytes = 2 -> header = 0x22
        // RunLength = 1000 (0x03E8), deltaLcn = +500 (0x01F4) -> StartLcn = 500
        // Run 2: lengthBytes = 1, offsetBytes = 2 -> header = 0x21
        // RunLength = 50 (0x32), deltaLcn = +200 (0x00C8) -> StartLcn = 500 + 200 = 700
        // Terminator: 0x00
        byte[] stream =
        {
            0x22, 0xE8, 0x03, 0xF4, 0x01,
            0x21, 0x32, 0xC8, 0x00,
            0x00
        };

        var runs = NtfsMftRecordParser.DecodeDataRuns(stream);

        Assert.Equal(2, runs.Count);

        Assert.Equal(500, runs[0].StartLcn);
        Assert.Equal(1000, runs[0].ClusterCount);
        Assert.False(runs[0].IsSparse);

        Assert.Equal(700, runs[1].StartLcn);
        Assert.Equal(50, runs[1].ClusterCount);
        Assert.False(runs[1].IsSparse);
    }

    [Fact]
    public void DecodeDataRuns_WithNegativeDeltaLcn_DecodesCorrectLcn()
    {
        // Run 1: header = 0x22, length = 1000, delta = +1000 (0x03E8) -> StartLcn = 1000
        // Run 2: header = 0x22, length = 200, delta = -300 -> 0xFED4 (in 2 bytes little endian: 0xD4, 0xFE)
        // High bit is 1, so negative sign extension applies. StartLcn = 1000 - 300 = 700.
        // Terminator: 0x00
        byte[] stream =
        {
            0x22, 0xE8, 0x03, 0xE8, 0x03,
            0x22, 0xC8, 0x00, 0xD4, 0xFE,
            0x00
        };

        var runs = NtfsMftRecordParser.DecodeDataRuns(stream);

        Assert.Equal(2, runs.Count);
        Assert.Equal(1000, runs[0].StartLcn);
        Assert.Equal(1000, runs[0].ClusterCount);

        Assert.Equal(700, runs[1].StartLcn);
        Assert.Equal(200, runs[1].ClusterCount);
        Assert.False(runs[1].IsSparse);
    }

    [Fact]
    public void DecodeDataRuns_WithSparseRun_DecodesOffsetBytesZero()
    {
        // Run 1: header = 0x22, length = 100, delta = +500 -> StartLcn = 500
        // Run 2: header = 0x02 (offsetBytes = 0, lengthBytes = 2), length = 300 -> StartLcn = 0, IsSparse = true
        // Run 3: header = 0x22, length = 50, delta = +100 -> StartLcn = 500 + 100 = 600
        // Terminator: 0x00
        byte[] stream =
        {
            0x22, 0x64, 0x00, 0xF4, 0x01,
            0x02, 0x2C, 0x01,
            0x22, 0x32, 0x00, 0x64, 0x00,
            0x00
        };

        var runs = NtfsMftRecordParser.DecodeDataRuns(stream);

        Assert.Equal(3, runs.Count);

        // Run 1
        Assert.Equal(500, runs[0].StartLcn);
        Assert.Equal(100, runs[0].ClusterCount);
        Assert.False(runs[0].IsSparse);

        // Run 2 (Sparse)
        Assert.Equal(0, runs[1].StartLcn);
        Assert.Equal(300, runs[1].ClusterCount);
        Assert.True(runs[1].IsSparse);

        // Run 3
        Assert.Equal(600, runs[2].StartLcn);
        Assert.Equal(50, runs[2].ClusterCount);
        Assert.False(runs[2].IsSparse);
    }

    #endregion

    #region 4. ParseAttributes Tests

    [Fact]
    public void ParseAttributes_WithStandardInformation_ParsesTimestampsAndAttributes()
    {
        byte[] record = new byte[1024];
        ushort firstAttrOffset = 56;
        int offset = firstAttrOffset;

        // $STANDARD_INFORMATION (0x10)
        uint attrType = 0x10;
        uint attrLength = 72;
        byte nonResident = 0;
        ushort valueOffset = 24;
        uint valueLength = 48;

        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(offset, 4), attrType);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(offset + 4, 4), attrLength);
        record[offset + 8] = nonResident;
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(offset + 16, 4), valueLength);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(offset + 20, 2), valueOffset);

        // Standard Information content
        long cFileTime = 133500000000000000L;
        long mFileTime = 133500010000000000L;
        long aFileTime = 133500020000000000L;
        uint fileAttrs = 0x20; // Archive

        int valStart = offset + valueOffset;
        BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(valStart, 8), cFileTime);
        BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(valStart + 8, 8), mFileTime);
        BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(valStart + 24, 8), aFileTime);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(valStart + 32, 4), fileAttrs);

        // Attribute terminator 0xFFFFFFFF
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(offset + (int)attrLength, 4), 0xFFFFFFFF);

        var parsed = NtfsMftRecordParser.ParseAttributes(record, firstAttrOffset);

        Assert.NotNull(parsed.StandardInformation);
        Assert.Equal(fileAttrs, parsed.StandardInformation.FileAttributes);
        Assert.Equal(DateTimeOffset.FromFileTime(cFileTime).UtcTicks, parsed.StandardInformation.CreatedUtcTicks);
        Assert.Equal(DateTimeOffset.FromFileTime(mFileTime).UtcTicks, parsed.StandardInformation.ModifiedUtcTicks);
        Assert.Equal(DateTimeOffset.FromFileTime(aFileTime).UtcTicks, parsed.StandardInformation.AccessedUtcTicks);
    }

    [Fact]
    public void ParseAttributes_WithMultipleFileNames_PreservesAllNamesAndNamespaces()
    {
        byte[] record = new byte[1024];
        ushort firstAttrOffset = 56;
        int offset = firstAttrOffset;

        // Add 2 $FILE_NAME attributes: DOS (namespace 2) and Win32 (namespace 1)
        void WriteFileNameAttr(ref int curOffset, string name, byte fnNamespace, ulong parentRecordNum, long allocSize, long realSize)
        {
            byte[] nameBytes = Encoding.Unicode.GetBytes(name);
            byte fnNameLen = (byte)name.Length;
            ushort valOffset = 24;
            uint valLen = (uint)(66 + nameBytes.Length);
            uint attrLen = (uint)((valOffset + valLen + 7) & ~7);

            BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(curOffset, 4), 0x30); // $FILE_NAME
            BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(curOffset + 4, 4), attrLen);
            record[curOffset + 8] = 0; // Resident
            BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(curOffset + 16, 4), valLen);
            BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(curOffset + 20, 2), valOffset);

            int valStart = curOffset + valOffset;
            BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(valStart, 8), parentRecordNum);
            BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(valStart + 40, 8), allocSize);
            BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(valStart + 48, 8), realSize);
            BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(valStart + 56, 4), 0x20); // Flags
            record[valStart + 64] = fnNameLen;
            record[valStart + 65] = fnNamespace;
            nameBytes.CopyTo(record, valStart + 66);

            curOffset += (int)attrLen;
        }

        WriteFileNameAttr(ref offset, "SHORT~1.TXT", 2 /* DOS */, 5UL, 4096, 120);
        WriteFileNameAttr(ref offset, "LongFileName.txt", 1 /* Win32 */, 5UL, 4096, 120);

        // Terminator
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(offset, 4), 0xFFFFFFFF);

        var parsed = NtfsMftRecordParser.ParseAttributes(record, firstAttrOffset);

        Assert.Equal(2, parsed.FileNames.Count);
        Assert.Equal("SHORT~1.TXT", parsed.FileNames[0].Name);
        Assert.Equal(2, parsed.FileNames[0].Namespace);
        Assert.Equal("LongFileName.txt", parsed.FileNames[1].Name);
        Assert.Equal(1, parsed.FileNames[1].Namespace);
        Assert.Equal(5UL, parsed.FileNames[1].ParentDirectoryRecordNumber);
    }

    [Fact]
    public void ParseAttributes_WithResidentData_SetsAllocatedAndRealSize()
    {
        byte[] record = new byte[1024];
        ushort firstAttrOffset = 56;
        int offset = firstAttrOffset;

        uint attrType = 0x80; // $DATA
        uint attrLength = 48;
        byte nonResident = 0;
        uint valueLength = 25; // 25 bytes
        ushort valueOffset = 24;

        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(offset, 4), attrType);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(offset + 4, 4), attrLength);
        record[offset + 8] = nonResident;
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(offset + 16, 4), valueLength);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(offset + 20, 2), valueOffset);

        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(offset + (int)attrLength, 4), 0xFFFFFFFF);

        var parsed = NtfsMftRecordParser.ParseAttributes(record, firstAttrOffset);

        Assert.Single(parsed.DataStreams);
        var ds = parsed.DataStreams[0];
        Assert.False(ds.IsNonResident);
        Assert.Equal(25, ds.RealSize);
        // (25 + 7) & ~7 = 32
        Assert.Equal(32, ds.AllocatedSize);
        Assert.Empty(ds.DataRuns);
    }

    [Fact]
    public void ParseAttributes_WithNonResidentData_LowestVcnZeroVsNonZero()
    {
        byte[] record = new byte[1024];
        ushort firstAttrOffset = 56;
        int offset = firstAttrOffset;

        // Stream 1: lowestVcn == 0
        uint attrLength = 80;
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(offset, 4), 0x80);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(offset + 4, 4), attrLength);
        record[offset + 8] = 1; // Non-resident
        BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(offset + 16, 8), 0L); // lowestVcn = 0
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(offset + 32, 2), 64); // dataRunsOffset
        BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(offset + 40, 8), 1048576L); // allocLength
        BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(offset + 48, 8), 500000L); // fileSize
        // Data run at offset 64: header 0x22, len 100, delta 200, terminator 0x00
        byte[] runData = { 0x22, 0x64, 0x00, 0xC8, 0x00, 0x00 };
        runData.CopyTo(record, offset + 64);

        offset += (int)attrLength;

        // Stream 2: lowestVcn > 0 (continuation extent)
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(offset, 4), 0x80);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(offset + 4, 4), attrLength);
        record[offset + 8] = 1; // Non-resident
        BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(offset + 16, 8), 50L); // lowestVcn = 50
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(offset + 32, 2), 64);
        BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(offset + 40, 8), 1048576L);
        BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(offset + 48, 8), 500000L);

        offset += (int)attrLength;
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(offset, 4), 0xFFFFFFFF);

        var parsed = NtfsMftRecordParser.ParseAttributes(record, firstAttrOffset);

        Assert.Equal(2, parsed.DataStreams.Count);

        // Stream 1: lowestVcn == 0 -> size populated
        Assert.True(parsed.DataStreams[0].IsNonResident);
        Assert.Equal(1048576L, parsed.DataStreams[0].AllocatedSize);
        Assert.Equal(500000L, parsed.DataStreams[0].RealSize);
        Assert.Single(parsed.DataStreams[0].DataRuns);

        // Stream 2: lowestVcn > 0 -> allocLength and realSize remain 0
        Assert.True(parsed.DataStreams[1].IsNonResident);
        Assert.Equal(0L, parsed.DataStreams[1].AllocatedSize);
        Assert.Equal(0L, parsed.DataStreams[1].RealSize);
    }

    [Fact]
    public void ParseAttributes_WithCompressedData_ReadsCompressedSizeAtOffset64()
    {
        byte[] record = new byte[1024];
        ushort firstAttrOffset = 56;
        int offset = firstAttrOffset;

        uint attrLength = 80;
        ushort attrFlags = 0x0001; // Compressed flag (attrFlags & 0x8001 != 0)
        ushort dataRunsOffset = 72; // >= 0x48 (72 dec)

        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(offset, 4), 0x80);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(offset + 4, 4), attrLength);
        record[offset + 8] = 1; // Non-resident
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(offset + 12, 2), attrFlags);
        BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(offset + 16, 8), 0L); // lowestVcn = 0
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(offset + 32, 2), dataRunsOffset);
        BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(offset + 40, 8), 200000L); // default uncompressed alloc
        BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(offset + 48, 8), 180000L); // fileSize
        BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(offset + 64, 8), 65536L);  // CompressedSize at offset 64

        // Terminator at offset + attrLength
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(offset + (int)attrLength, 4), 0xFFFFFFFF);

        var parsed = NtfsMftRecordParser.ParseAttributes(record, firstAttrOffset);

        Assert.Single(parsed.DataStreams);
        var ds = parsed.DataStreams[0];
        Assert.True(ds.IsNonResident);
        Assert.True(ds.IsCompressed);
        Assert.Equal(65536L, ds.AllocatedSize);
        Assert.Equal(180000L, ds.RealSize);
    }

    [Fact]
    public void ParseAttributes_WithReparsePoint_ParsesReparseTag()
    {
        byte[] record = new byte[1024];
        ushort firstAttrOffset = 56;
        int offset = firstAttrOffset;

        uint attrType = 0xC0; // $REPARSE_POINT
        uint attrLength = 32;
        ushort valueOffset = 24;
        uint reparseTag = 0xA0000003; // IO_REPARSE_TAG_MOUNT_POINT

        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(offset, 4), attrType);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(offset + 4, 4), attrLength);
        record[offset + 8] = 0; // Resident
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(offset + 20, 2), valueOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(offset + valueOffset, 4), reparseTag);

        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(offset + (int)attrLength, 4), 0xFFFFFFFF);

        var parsed = NtfsMftRecordParser.ParseAttributes(record, firstAttrOffset);

        Assert.NotNull(parsed.ReparseInfo);
        Assert.Equal(reparseTag, parsed.ReparseInfo.ReparseTag);
    }

    #endregion
}
