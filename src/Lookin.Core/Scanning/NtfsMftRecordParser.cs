using System.Buffers.Binary;
using System.Text;

namespace Lookin.Core.Scanning;

public sealed record NtfsFileRecordHeader(
    string Magic,
    bool IsValidFile,
    bool IsInUse,
    bool IsDirectory,
    ushort SequenceNumber,
    ushort HardLinkCount,
    ushort FirstAttributeOffset,
    uint BytesInUse,
    uint BytesAllocated,
    ulong BaseFileRecordSegment,
    uint RecordNumber);

public sealed record NtfsDataRun(
    long StartLcn,
    long ClusterCount,
    bool IsSparse);

public sealed record NtfsStandardInformation(
    long CreatedUtcTicks,
    long ModifiedUtcTicks,
    long AccessedUtcTicks,
    uint FileAttributes);

public sealed record NtfsFileName(
    ulong ParentDirectoryRecordNumber,
    string Name,
    byte Namespace,
    long AllocatedSize,
    long RealSize,
    uint Flags);

public sealed record NtfsDataStream(
    string Name,
    bool IsNonResident,
    long AllocatedSize,
    long RealSize,
    IReadOnlyList<NtfsDataRun> DataRuns,
    bool IsCompressed = false,
    bool IsSparse = false);

public sealed record NtfsReparseInfo(
    uint ReparseTag);

public sealed record NtfsParsedAttributes(
    NtfsStandardInformation? StandardInformation,
    IReadOnlyList<NtfsFileName> FileNames,
    IReadOnlyList<NtfsDataStream> DataStreams,
    NtfsReparseInfo? ReparseInfo);

public static class NtfsMftRecordParser
{
    public static bool ApplyUsaFixup(byte[] recordBytes, int bytesPerSector = 512) =>
        ApplyUsaFixup(recordBytes.AsSpan(), bytesPerSector);

    public static bool ApplyUsaFixup(Span<byte> recordBytes, int bytesPerSector = 512)
    {
        if (recordBytes.Length < 48 || bytesPerSector <= 0)
            return false;

        ushort usaOffset = BinaryPrimitives.ReadUInt16LittleEndian(recordBytes.Slice(4, 2));
        ushort usaCount = BinaryPrimitives.ReadUInt16LittleEndian(recordBytes.Slice(6, 2));

        if (usaCount < 2 || usaOffset + usaCount * 2 > recordBytes.Length)
            return false;

        ushort updateSequenceNumber = BinaryPrimitives.ReadUInt16LittleEndian(recordBytes.Slice(usaOffset, 2));

        for (int i = 0; i < usaCount - 1; i++)
        {
            int sectorEndOffset = (i + 1) * bytesPerSector - 2;
            if (sectorEndOffset + 2 > recordBytes.Length)
                return false;

            ushort sectorTag = BinaryPrimitives.ReadUInt16LittleEndian(recordBytes.Slice(sectorEndOffset, 2));
            if (sectorTag != updateSequenceNumber)
                return false;

            ushort replacement = BinaryPrimitives.ReadUInt16LittleEndian(recordBytes.Slice(usaOffset + 2 * (i + 1), 2));
            BinaryPrimitives.WriteUInt16LittleEndian(recordBytes.Slice(sectorEndOffset, 2), replacement);
        }

        return true;
    }

    public static NtfsFileRecordHeader ParseFileRecordHeader(byte[] recordBytes) =>
        ParseFileRecordHeader(recordBytes.AsSpan());

    public static NtfsFileRecordHeader ParseFileRecordHeader(ReadOnlySpan<byte> recordBytes)
    {
        if (recordBytes.Length < 48)
        {
            return new NtfsFileRecordHeader(
                Magic: string.Empty,
                IsValidFile: false,
                IsInUse: false,
                IsDirectory: false,
                SequenceNumber: 0,
                HardLinkCount: 0,
                FirstAttributeOffset: 0,
                BytesInUse: 0,
                BytesAllocated: 0,
                BaseFileRecordSegment: 0,
                RecordNumber: 0);
        }

        string magic = Encoding.ASCII.GetString(recordBytes.Slice(0, 4));
        bool isValid = magic == "FILE";

        ushort seqNum = BinaryPrimitives.ReadUInt16LittleEndian(recordBytes.Slice(16, 2));
        ushort linkCount = BinaryPrimitives.ReadUInt16LittleEndian(recordBytes.Slice(18, 2));
        ushort firstAttrOffset = BinaryPrimitives.ReadUInt16LittleEndian(recordBytes.Slice(20, 2));
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(recordBytes.Slice(22, 2));
        bool inUse = (flags & 0x01) != 0;
        bool isDir = (flags & 0x02) != 0;

        uint bytesInUse = BinaryPrimitives.ReadUInt32LittleEndian(recordBytes.Slice(24, 4));
        uint bytesAllocated = BinaryPrimitives.ReadUInt32LittleEndian(recordBytes.Slice(28, 4));
        ulong baseRecord = BinaryPrimitives.ReadUInt64LittleEndian(recordBytes.Slice(32, 8));
        uint recordNum = recordBytes.Length >= 48 ? BinaryPrimitives.ReadUInt32LittleEndian(recordBytes.Slice(44, 4)) : 0;

        return new NtfsFileRecordHeader(
            Magic: magic,
            IsValidFile: isValid,
            IsInUse: inUse,
            IsDirectory: isDir,
            SequenceNumber: seqNum,
            HardLinkCount: linkCount,
            FirstAttributeOffset: firstAttrOffset,
            BytesInUse: bytesInUse,
            BytesAllocated: bytesAllocated,
            BaseFileRecordSegment: baseRecord,
            RecordNumber: recordNum);
    }

    public static IReadOnlyList<NtfsDataRun> DecodeDataRuns(byte[] dataRuns) =>
        DecodeDataRuns(dataRuns.AsSpan());

    public static IReadOnlyList<NtfsDataRun> DecodeDataRuns(ReadOnlySpan<byte> dataRunsSpan)
    {
        var runs = new List<NtfsDataRun>();
        int offset = 0;
        long currentLcn = 0;

        while (offset < dataRunsSpan.Length)
        {
            byte header = dataRunsSpan[offset++];
            if (header == 0)
                break;

            int lengthBytes = header & 0x0F;
            int offsetBytes = (header >> 4) & 0x0F;

            if (lengthBytes == 0 || offset + lengthBytes + offsetBytes > dataRunsSpan.Length)
                break;

            long runLength = 0;
            for (int i = 0; i < lengthBytes; i++)
            {
                runLength |= ((long)dataRunsSpan[offset++]) << (i * 8);
            }

            bool isSparse = offsetBytes == 0;
            if (!isSparse)
            {
                long deltaLcn = 0;
                for (int i = 0; i < offsetBytes; i++)
                {
                    deltaLcn |= ((long)dataRunsSpan[offset++]) << (i * 8);
                }

                // Sign-extend if negative
                if ((dataRunsSpan[offset - 1] & 0x80) != 0)
                {
                    deltaLcn |= (-1L << (offsetBytes * 8));
                }

                currentLcn += deltaLcn;
            }

            runs.Add(new NtfsDataRun(isSparse ? 0 : currentLcn, runLength, isSparse));
        }

        return runs;
    }

    public static NtfsParsedAttributes ParseAttributes(byte[] recordBytes, ushort firstAttributeOffset) =>
        ParseAttributes(recordBytes.AsSpan(), firstAttributeOffset);

    public static NtfsParsedAttributes ParseAttributes(ReadOnlySpan<byte> recordBytes, ushort firstAttributeOffset)
    {
        int offset = firstAttributeOffset;
        NtfsStandardInformation? stdInfo = null;
        var fileNames = new List<NtfsFileName>();
        var dataStreams = new List<NtfsDataStream>();
        NtfsReparseInfo? reparseInfo = null;

        while (offset + 8 <= recordBytes.Length)
        {
            uint attrType = BinaryPrimitives.ReadUInt32LittleEndian(recordBytes.Slice(offset, 4));
            if (attrType == 0xFFFFFFFF) // End of attributes
                break;

            uint attrLength = BinaryPrimitives.ReadUInt32LittleEndian(recordBytes.Slice(offset + 4, 4));
            if (attrLength < 8 || offset + attrLength > (uint)recordBytes.Length)
                break;

            var attrSpan = recordBytes.Slice(offset, (int)attrLength);
            byte nonResident = attrSpan[8];
            byte nameLength = attrSpan[9];
            ushort nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(attrSpan.Slice(10, 2));

            string attrName = string.Empty;
            if (nameLength > 0 && nameOffset + nameLength * 2 <= attrLength)
            {
                attrName = Encoding.Unicode.GetString(attrSpan.Slice(nameOffset, nameLength * 2));
            }

            if (attrType == 0x10) // $STANDARD_INFORMATION
            {
                if (nonResident == 0)
                {
                    ushort valueOffset = BinaryPrimitives.ReadUInt16LittleEndian(attrSpan.Slice(20, 2));
                    uint valueLength = BinaryPrimitives.ReadUInt32LittleEndian(attrSpan.Slice(16, 4));
                    if (valueOffset + 36 <= attrLength)
                    {
                        var valSpan = attrSpan.Slice(valueOffset, (int)valueLength);
                        long cTime = BinaryPrimitives.ReadInt64LittleEndian(valSpan.Slice(0, 8));
                        long mTime = BinaryPrimitives.ReadInt64LittleEndian(valSpan.Slice(8, 8));
                        long aTime = BinaryPrimitives.ReadInt64LittleEndian(valSpan.Slice(24, 8));
                        uint fileAttrs = BinaryPrimitives.ReadUInt32LittleEndian(valSpan.Slice(32, 4));

                        stdInfo = new NtfsStandardInformation(
                            CreatedUtcTicks: ConvertFileTimeToUtcTicks(cTime),
                            ModifiedUtcTicks: ConvertFileTimeToUtcTicks(mTime),
                            AccessedUtcTicks: ConvertFileTimeToUtcTicks(aTime),
                            FileAttributes: fileAttrs);
                    }
                }
            }
            else if (attrType == 0x30) // $FILE_NAME
            {
                if (nonResident == 0)
                {
                    ushort valueOffset = BinaryPrimitives.ReadUInt16LittleEndian(attrSpan.Slice(20, 2));
                    if (valueOffset + 66 <= attrLength)
                    {
                        var valSpan = attrSpan.Slice(valueOffset);
                        ulong parentRef = BinaryPrimitives.ReadUInt64LittleEndian(valSpan.Slice(0, 8));
                        ulong parentRecordNum = parentRef & 0x0000FFFFFFFFFFFFUL;
                        long allocSize = BinaryPrimitives.ReadInt64LittleEndian(valSpan.Slice(40, 8));
                        long realSize = BinaryPrimitives.ReadInt64LittleEndian(valSpan.Slice(48, 8));
                        uint fnFlags = BinaryPrimitives.ReadUInt32LittleEndian(valSpan.Slice(56, 4));
                        byte fnNameLen = valSpan[64];
                        byte fnNamespace = valSpan[65];

                        string fnName = string.Empty;
                        if (66 + fnNameLen * 2 <= valSpan.Length)
                        {
                            fnName = Encoding.Unicode.GetString(valSpan.Slice(66, fnNameLen * 2));
                        }

                        fileNames.Add(new NtfsFileName(parentRecordNum, fnName, fnNamespace, allocSize, realSize, fnFlags));
                    }
                }
            }
            else if (attrType == 0x80) // $DATA
            {
                if (nonResident == 0)
                {
                    uint valueLength = BinaryPrimitives.ReadUInt32LittleEndian(attrSpan.Slice(16, 4));
                    long allocSize = (valueLength + 7) & ~7;
                    dataStreams.Add(new NtfsDataStream(attrName, false, allocSize, valueLength, Array.Empty<NtfsDataRun>()));
                }
                else
                {
                    if (attrSpan.Length >= 0x40)
                    {
                        long lowestVcn = BinaryPrimitives.ReadInt64LittleEndian(attrSpan.Slice(16, 8));
                        ushort dataRunsOffset = BinaryPrimitives.ReadUInt16LittleEndian(attrSpan.Slice(32, 2));
                        ushort attrFlags = BinaryPrimitives.ReadUInt16LittleEndian(attrSpan.Slice(12, 2));

                        long allocLength = 0;
                        long fileSize = 0;

                        if (lowestVcn == 0)
                        {
                            allocLength = BinaryPrimitives.ReadInt64LittleEndian(attrSpan.Slice(40, 8));
                            fileSize = BinaryPrimitives.ReadInt64LittleEndian(attrSpan.Slice(48, 8));

                            if ((attrFlags & 0x8001) != 0 && dataRunsOffset >= 0x48 && attrSpan.Length >= 0x48)
                            {
                                allocLength = BinaryPrimitives.ReadInt64LittleEndian(attrSpan.Slice(64, 8));
                            }
                        }

                        var dataRuns = (dataRunsOffset > 0 && dataRunsOffset < attrLength)
                            ? DecodeDataRuns(attrSpan.Slice(dataRunsOffset))
                            : Array.Empty<NtfsDataRun>();

                        bool isCompressed = (attrFlags & 0x0001) != 0;
                        bool isSparse = (attrFlags & 0x8000) != 0;

                        dataStreams.Add(new NtfsDataStream(attrName, true, allocLength, fileSize, dataRuns, isCompressed, isSparse));
                    }
                }
            }
            else if (attrType == 0xC0) // $REPARSE_POINT
            {
                if (nonResident == 0)
                {
                    ushort valueOffset = BinaryPrimitives.ReadUInt16LittleEndian(attrSpan.Slice(20, 2));
                    if (valueOffset + 4 <= attrLength)
                    {
                        uint tag = BinaryPrimitives.ReadUInt32LittleEndian(attrSpan.Slice(valueOffset, 4));
                        reparseInfo = new NtfsReparseInfo(tag);
                    }
                }
            }

            offset += (int)attrLength;
        }

        return new NtfsParsedAttributes(stdInfo, fileNames, dataStreams, reparseInfo);
    }

    private static long ConvertFileTimeToUtcTicks(long fileTime)
    {
        try
        {
            if (fileTime <= 0) return 0;
            return DateTimeOffset.FromFileTime(fileTime).UtcTicks;
        }
        catch
        {
            return 0;
        }
    }
}
