// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/DirectoryEntry.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using System.Diagnostics;
using System.Runtime.InteropServices;
using SingFat.OnDisk;

namespace SingFat.Directories;

/// <summary>
/// Port of Singularity's 32-byte FAT short DirectoryEntry structure.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct DirectoryEntry
{
    internal const uint Length = 32;

    internal const byte Name00FreeEntry = 0xe5;
    internal const byte Name00LastFreeEntry = 0x00;
    internal const byte Name00ReallyE5 = 0x05;

    internal const byte AsciiSpace = 0x20;
    internal const byte AsciiPeriod = 0x2e;

    internal const byte AttributeReadOnly = 0x01;
    internal const byte AttributeHidden = 0x02;
    internal const byte AttributeSystem = 0x04;
    internal const byte AttributeVolumeId = 0x08;
    internal const byte AttributeDirectory = 0x10;
    internal const byte AttributeArchive = 0x20;
    internal const byte AttributeLongName =
        AttributeReadOnly | AttributeHidden | AttributeSystem | AttributeVolumeId;
    internal const byte AttributeLongNameMask =
        AttributeLongName | AttributeDirectory | AttributeArchive;

    internal const byte AttributeMutable =
        AttributeReadOnly | AttributeHidden | AttributeSystem;

    private const int DayShift = 0;
    private const int MonthShift = 5;
    private const int YearShift = 9;
    private const int BaseYear = 1980;

    private const int TwoSecondShift = 0;
    private const int MinuteShift = 5;
    private const int HourShift = 11;

    internal const int ShortNameMaxLength = 12;
    internal const int ShortNameEntryLength = 11;
    internal const int ShortNameMaxBaseName = 8;
    internal const int ShortNameMaxExtension = 3;

    private byte name00;
    private byte name01;
    private byte name02;
    private byte name03;
    private byte name04;
    private byte name05;
    private byte name06;
    private byte name07;
    private byte name08;
    private byte name09;
    private byte name10;
    private byte attribute;
    private byte ntReserved;
    private byte creationTimeTenths;
    private ushort creationTime;
    private ushort creationDate;
    private ushort lastAccessDate;
    private ushort firstClusterHi;
    private ushort lastWriteTime;
    private ushort lastWriteDate;
    private ushort firstClusterLo;
    private uint fileSize;

    internal readonly bool IsFreeEntry => name00 == Name00FreeEntry;

    internal readonly bool IsFinalFreeEntry => name00 == Name00LastFreeEntry;

    internal readonly bool IsLongEntry =>
        attribute == AttributeLongName && !IsFinalFreeEntry && !IsFreeEntry;

    internal readonly bool IsShortEntry =>
        attribute != AttributeLongName &&
        (attribute & AttributeVolumeId) == 0 &&
        !IsFreeEntry &&
        !IsFinalFreeEntry;

    internal readonly bool IsFile =>
        (attribute & (AttributeDirectory | AttributeVolumeId)) == 0;

    internal readonly bool IsDirectory =>
        (attribute & (AttributeDirectory | AttributeVolumeId)) == AttributeDirectory;

    internal readonly bool IsVolumeId =>
        (attribute & (AttributeDirectory | AttributeVolumeId)) == AttributeVolumeId;

    internal readonly bool IsParentPointer =>
        IsDirectory &&
        name00 == AsciiPeriod &&
        name01 == AsciiPeriod &&
        name02 == AsciiSpace &&
        name03 == AsciiSpace &&
        name04 == AsciiSpace &&
        name05 == AsciiSpace &&
        name06 == AsciiSpace &&
        name07 == AsciiSpace &&
        name08 == AsciiSpace &&
        name09 == AsciiSpace &&
        name10 == AsciiSpace;

    internal readonly bool IsSelfPointer =>
        IsDirectory &&
        name00 == AsciiPeriod &&
        name01 == AsciiSpace &&
        name02 == AsciiSpace &&
        name03 == AsciiSpace &&
        name04 == AsciiSpace &&
        name05 == AsciiSpace &&
        name06 == AsciiSpace &&
        name07 == AsciiSpace &&
        name08 == AsciiSpace &&
        name09 == AsciiSpace &&
        name10 == AsciiSpace;

    private ushort CreationTime
    {
        set => creationTime = ByteOrder.HostToLittleEndian(value);
    }

    private ushort CreationDate
    {
        set => creationDate = ByteOrder.HostToLittleEndian(value);
    }

    private ushort LastAccessDate
    {
        readonly get => ByteOrder.LittleEndianToHost(lastAccessDate);
        set => lastAccessDate = ByteOrder.HostToLittleEndian(value);
    }

    internal readonly DateTime CreationDateTime
    {
        get
        {
            ushort date = ByteOrder.LittleEndianToHost(creationDate);
            ushort time = ByteOrder.LittleEndianToHost(creationTime);
            return GenDateTime(date, time);
        }
    }

    internal readonly DateTime LastWriteDateTime
    {
        get
        {
            ushort date = ByteOrder.LittleEndianToHost(lastWriteDate);
            ushort time = ByteOrder.LittleEndianToHost(lastWriteTime);
            return GenDateTime(date, time);
        }
    }

    internal readonly DateTime LastAccessDateTime
    {
        get
        {
            ushort date = ByteOrder.LittleEndianToHost(lastAccessDate);
            return GenDate(date);
        }
    }

    internal uint FirstCluster
    {
        readonly get =>
            ((uint)ByteOrder.LittleEndianToHost(firstClusterHi) << 16) +
            ByteOrder.LittleEndianToHost(firstClusterLo);
        set
        {
            firstClusterHi = ByteOrder.HostToLittleEndian((ushort)(value >> 16));
            firstClusterLo = ByteOrder.HostToLittleEndian((ushort)(value & 0xffff));
        }
    }

    private ushort LastWriteTime
    {
        readonly get => ByteOrder.LittleEndianToHost(lastWriteTime);
        set => lastWriteTime = ByteOrder.HostToLittleEndian(value);
    }

    private ushort LastWriteDate
    {
        readonly get => ByteOrder.LittleEndianToHost(lastWriteDate);
        set => lastWriteDate = ByteOrder.HostToLittleEndian(value);
    }

    internal uint FileSize
    {
        readonly get => ByteOrder.LittleEndianToHost(fileSize);
        private set => fileSize = ByteOrder.HostToLittleEndian(value);
    }

    // Original bug (DirectoryEntry.sg, MutableAttributes): the setter cleared the Directory/Archive bits instead of
    // preserving them, so updating ReadOnly/Hidden/System on a directory turned it into a file.
    internal byte MutableAttributes
    {
        readonly get => (byte)(attribute & AttributeMutable);
        set => attribute = (byte)((attribute & ~AttributeMutable) | (value & AttributeMutable));
    }

    private static DateTime GenDateTime(ushort date, ushort time)
    {
        if (date == 0)
        {
            return DateTime.MinValue;
        }

        int year = (date >> YearShift) + BaseYear;
        int month = (date >> MonthShift) & 0x0f;
        int day = date & 0x1f;
        int hour = time >> HourShift;
        int minute = (time >> MinuteShift) & 0x3f;
        int second = (time & 0x1f) * 2;

        if (month is < 1 or > 12 || day is < 1 or > 31 || hour > 23 || minute > 59 || second > 59)
        {
            return DateTime.MinValue;
        }

        day = Math.Min(day, DateTime.DaysInMonth(year, month));
        return new DateTime(year, month, day, hour, minute, second, DateTimeKind.Unspecified);
    }

    private static DateTime GenDate(ushort date) => GenDateTime(date, 0);

    private static ushort MakeDate(DateTime when)
    {
        Debug.Assert(when.Year >= BaseYear);
        return (ushort)(((when.Year - BaseYear) << YearShift) |
                        (when.Month << MonthShift) |
                        (when.Day << DayShift));
    }

    private static ushort MakeTime(DateTime when) =>
        (ushort)((when.Hour << HourShift) |
                 (when.Minute << MinuteShift) |
                 ((when.Second / 2) << TwoSecondShift));

    private static byte MakeTenths(DateTime when) =>
        (byte)(((when.Second % 2) * 100) + (when.Millisecond / 10));

    internal void Invalidate(bool toBeLastEntry)
    {
        name00 = toBeLastEntry ? Name00LastFreeEntry : Name00FreeEntry;
        name01 = name02 = name03 = name04 = 0;
        name05 = name06 = name07 = name08 = 0;
        name09 = name10 = 0;
        attribute = 0;
        ntReserved = 0;
        creationTimeTenths = 0;
        creationTime = 0;
        creationDate = 0;
        lastAccessDate = 0;
        lastWriteTime = 0;
        lastWriteDate = 0;
        firstClusterLo = 0;
        firstClusterHi = 0;
        fileSize = 0;
    }

    private void Initialize(char[] shortNameEntry, byte attributes, uint cluster)
    {
        Debug.Assert(shortNameEntry.Length == ShortNameEntryLength);
        CopyShortNameEntry(shortNameEntry);
        SetInitialMetaData(attributes, cluster);
    }

    private void SetInitialMetaData(byte attributes, uint cluster)
    {
        DateTime now = DateTime.Now;
        ushort time = MakeTime(now);
        ushort date = MakeDate(now);

        attribute = attributes;
        ntReserved = 0;
        FirstCluster = cluster;
        CreationDate = date;
        CreationTime = time;
        creationTimeTenths = MakeTenths(now);
        LastAccessDate = date;
        LastWriteTime = time;
        LastWriteDate = date;
        FileSize = 0;
    }

    internal void InitializeAsDirectory(char[] validName, uint cluster) =>
        Initialize(validName, AttributeDirectory, cluster);

    internal void InitializeAsFile(char[] validName, uint cluster) =>
        Initialize(validName, AttributeArchive, cluster);

    internal void InitializeAsVolumeId(char[] validName) =>
        Initialize(validName, AttributeVolumeId, 0);

    internal void InitializeAsParentPointer(uint parentCluster)
    {
        name00 = name01 = AsciiPeriod;
        name02 = name03 = name04 = AsciiSpace;
        name05 = name06 = name07 = AsciiSpace;
        name08 = name09 = name10 = AsciiSpace;
        SetInitialMetaData(AttributeDirectory, parentCluster);
    }

    internal void InitializeAsSelfPointer(uint firstCluster)
    {
        name00 = AsciiPeriod;
        name01 = name02 = name03 = name04 = AsciiSpace;
        name05 = name06 = name07 = name08 = AsciiSpace;
        name09 = name10 = AsciiSpace;
        SetInitialMetaData(AttributeDirectory, firstCluster);
    }

    internal bool UpdateAccessTime()
    {
        ushort now = MakeDate(DateTime.Now);
        if (LastAccessDate != now)
        {
            LastAccessDate = now;
            return true;
        }

        return false;
    }

    internal bool UpdateFileSize(uint newFileBytes)
    {
        bool updated = UpdateWriteTime();
        if (FileSize != newFileBytes)
        {
            FileSize = newFileBytes;
            updated = true;
        }

        return updated;
    }

    internal bool UpdateFirstCluster(uint firstCluster)
    {
        bool updated = UpdateWriteTime();
        if (FirstCluster != firstCluster)
        {
            Debug.Assert(FirstCluster == 0 || firstCluster == 0);
            FirstCluster = firstCluster;
            updated = true;
        }

        return updated;
    }

    internal bool UpdateWriteTime()
    {
        DateTime now = DateTime.Now;
        ushort date = MakeDate(now);
        ushort time = MakeTime(now);
        if (LastWriteTime != time || LastWriteDate != date)
        {
            LastWriteTime = time;
            LastWriteDate = date;
            LastAccessDate = date;
            return true;
        }

        return false;
    }

    // Original bug (DirectoryEntry.sg): any char above 127 was accepted, and later narrowed with a (byte) cast,
    // so U+4E00 became 0x00 (end-of-directory marker) and U+05E5 became 0xE5 (deleted marker). '|' (0x7C) was
    // also missing from the invalid set. Short names are now restricted to printable ASCII (FAT spec section 6.1).
    internal static bool ValidShortNameCharacter(char c) =>
        c is >= (char)0x20 and <= (char)0x7E and not ((char)0x22 or (>= (char)0x2a and <= (char)0x2c) or
            (char)0x2e or (char)0x2f or (>= (char)0x3a and <= (char)0x3f) or
            (>= (char)0x5b and <= (char)0x5d) or (char)0x7c);

    internal static bool ValidShortName(char[] name)
    {
        if (name.Length is 0 or > ShortNameMaxLength)
        {
            return false;
        }

        if (name[0] == '.')
        {
            return false;
        }

        int dotLocation = -1;
        for (int i = 0; i < name.Length; i++)
        {
            char c = char.ToUpperInvariant(name[i]);
            if (ValidShortNameCharacter(c))
            {
                continue;
            }

            if (c == '.')
            {
                if (dotLocation > 0)
                {
                    return false;
                }

                dotLocation = i;
            }
            else
            {
                return false;
            }
        }

        if (dotLocation > 0)
        {
            if (name.Length - dotLocation > ShortNameMaxExtension + 1 ||
                dotLocation > ShortNameMaxBaseName)
            {
                return false;
            }
        }
        else if (name.Length > ShortNameMaxBaseName)
        {
            return false;
        }

        return true;
    }

    internal static bool ValidPackedName(char[] shortName)
    {
        if (shortName.Length != ShortNameEntryLength)
        {
            return false;
        }

        if (shortName[ShortNameMaxBaseName] == '.' ||
            shortName[ShortNameMaxBaseName - 1] == '.' ||
            shortName[0] == '.')
        {
            return false;
        }

        for (int i = 0; i < shortName.Length; i++)
        {
            char c = char.ToUpperInvariant(shortName[i]);
            if (!ValidShortNameCharacter(c))
            {
                return false;
            }
        }

        return true;
    }

    private static int UnpaddedLength(char[] shortName)
    {
        int l = shortName.Length;
        while (l > 0)
        {
            if (shortName[l - 1] != ' ')
            {
                return l;
            }

            l--;
        }

        return 0;
    }

    internal void CopyShortNameEntry(char[] shortNameEntry)
    {
        Debug.Assert(shortNameEntry.Length == ShortNameEntryLength);
        name00 = (byte)char.ToUpperInvariant(shortNameEntry[0]);
        name01 = (byte)char.ToUpperInvariant(shortNameEntry[1]);
        name02 = (byte)char.ToUpperInvariant(shortNameEntry[2]);
        name03 = (byte)char.ToUpperInvariant(shortNameEntry[3]);
        name04 = (byte)char.ToUpperInvariant(shortNameEntry[4]);
        name05 = (byte)char.ToUpperInvariant(shortNameEntry[5]);
        name06 = (byte)char.ToUpperInvariant(shortNameEntry[6]);
        name07 = (byte)char.ToUpperInvariant(shortNameEntry[7]);
        name08 = (byte)char.ToUpperInvariant(shortNameEntry[8]);
        name09 = (byte)char.ToUpperInvariant(shortNameEntry[9]);
        name10 = (byte)char.ToUpperInvariant(shortNameEntry[10]);

        // FAT spec section 6.1: a leading 0xE5 is stored as 0x05 so the entry is not mistaken for a deleted one.
        if (name00 == 0xE5)
        {
            name00 = 0x05;
        }
    }

    internal void PackShortName(char[] validShortName)
    {
        int upLength = UnpaddedLength(validShortName);
        int dot = upLength;

        for (int i = upLength - 1; i >= 0; i--)
        {
            if (validShortName[i] == '.')
            {
                dot = i;
                break;
            }
        }

        Debug.Assert(dot != 0);
        Debug.Assert(dot <= ShortNameMaxBaseName);
        Debug.Assert(upLength - dot - 1 <= ShortNameMaxExtension);

        name00 = name01 = name02 = name03 = name04 = name05 = AsciiSpace;
        name06 = name07 = name08 = name09 = name10 = AsciiSpace;

        switch (dot)
        {
            case 8:
                name07 = (byte)char.ToUpperInvariant(validShortName[7]);
                goto case 7;
            case 7:
                name06 = (byte)char.ToUpperInvariant(validShortName[6]);
                goto case 6;
            case 6:
                name05 = (byte)char.ToUpperInvariant(validShortName[5]);
                goto case 5;
            case 5:
                name04 = (byte)char.ToUpperInvariant(validShortName[4]);
                goto case 4;
            case 4:
                name03 = (byte)char.ToUpperInvariant(validShortName[3]);
                goto case 3;
            case 3:
                name02 = (byte)char.ToUpperInvariant(validShortName[2]);
                goto case 2;
            case 2:
                name01 = (byte)char.ToUpperInvariant(validShortName[1]);
                goto case 1;
            case 1:
                name00 = (byte)char.ToUpperInvariant(validShortName[0]);
                break;
        }

        switch (upLength - dot - 1)
        {
            case 3:
                name10 = (byte)char.ToUpperInvariant(validShortName[dot + 3]);
                goto case 2;
            case 2:
                name09 = (byte)char.ToUpperInvariant(validShortName[dot + 2]);
                goto case 1;
            case 1:
                name08 = (byte)char.ToUpperInvariant(validShortName[dot + 1]);
                break;
            case 0:
            case -1:
                break;
            default:
                Debug.Assert(false);
                break;
        }

        int bl = GetBaseLength();
        int tl = GetTailLength();
        Debug.Assert(bl + tl + 1 == upLength || (dot == upLength && dot == bl));
    }

    private readonly int GetTailLength() =>
        name10 != AsciiSpace ? 3 :
        name09 != AsciiSpace ? 2 :
        name08 != AsciiSpace ? 1 : 0;

    private readonly int GetBaseLength() =>
        name07 != AsciiSpace ? 8 :
        name06 != AsciiSpace ? 7 :
        name05 != AsciiSpace ? 6 :
        name04 != AsciiSpace ? 5 :
        name03 != AsciiSpace ? 4 :
        name02 != AsciiSpace ? 3 :
        name01 != AsciiSpace ? 2 :
        name00 != AsciiSpace ? 1 : 0;

    private readonly void CopyBase(int length, char[] s)
    {
        Debug.Assert(s.Length >= length && length > 0);
        switch (length)
        {
            case 8:
                s[7] = (char)name07;
                goto case 7;
            case 7:
                s[6] = (char)name06;
                goto case 6;
            case 6:
                s[5] = (char)name05;
                goto case 5;
            case 5:
                s[4] = (char)name04;
                goto case 4;
            case 4:
                s[3] = (char)name03;
                goto case 3;
            case 3:
                s[2] = (char)name02;
                goto case 2;
            case 2:
                s[1] = (char)name01;
                break;
            case 1:
                break;
        }

        s[0] = name00 == Name00ReallyE5 ? (char)0xe5 : (char)name00;
    }

    private readonly void CopyTail(int offset, int length, char[] s)
    {
        Debug.Assert(offset + length == s.Length);
        switch (length)
        {
            case 3:
                s[offset + 2] = (char)name10;
                goto case 2;
            case 2:
                s[offset + 1] = (char)name09;
                goto case 1;
            case 1:
                s[offset] = (char)name08;
                break;
            case 0:
                break;
        }
    }

    internal readonly char[] GetPath()
    {
        int baseLength = GetBaseLength();
        int tailLength = GetTailLength();

        if (tailLength == 0)
        {
            char[] path = new char[baseLength];
            CopyBase(baseLength, path);
            return path;
        }

        char[] fullPath = new char[baseLength + tailLength + 1];
        CopyBase(baseLength, fullPath);
        fullPath[baseLength] = (char)AsciiPeriod;
        CopyTail(baseLength + 1, tailLength, fullPath);
        return fullPath;
    }

    private static byte ChecksumStep(byte sum, byte newValue)
    {
        int s = sum;
        int t = ((s & 1) << 7) + (s >> 1);
        return unchecked((byte)(t + newValue));
    }

    internal readonly byte Checksum
    {
        get
        {
            byte sum = 0;
            sum = ChecksumStep(sum, name00);
            sum = ChecksumStep(sum, name01);
            sum = ChecksumStep(sum, name02);
            sum = ChecksumStep(sum, name03);
            sum = ChecksumStep(sum, name04);
            sum = ChecksumStep(sum, name05);
            sum = ChecksumStep(sum, name06);
            sum = ChecksumStep(sum, name07);
            sum = ChecksumStep(sum, name08);
            sum = ChecksumStep(sum, name09);
            sum = ChecksumStep(sum, name10);
            return sum;
        }
    }

    internal readonly int GetDirHashCode()
    {
        int length = GetBaseLength();
        int sum = length * 9601;

        switch (length)
        {
            case 8:
                sum += name07;
                goto case 7;
            case 7:
                sum += name06;
                goto case 6;
            case 6:
                sum += name05;
                goto case 5;
            case 5:
                sum += name04;
                goto case 4;
            case 4:
                sum += name03;
                goto case 3;
            case 3:
                sum += name02;
                goto case 2;
            case 2:
                sum += name01;
                goto case 1;
            case 1:
                sum += name00 == Name00ReallyE5 ? 0xe5 : name00;
                break;
            case 0:
                break;
        }

        length = GetTailLength();
        sum += length * 10313;
        switch (length)
        {
            case 3:
                sum += name10;
                goto case 2;
            case 2:
                sum += name09;
                goto case 1;
            case 1:
                sum += name08;
                break;
            case 0:
                break;
        }

        return sum & DHashtable.MaxKeyValue;
    }

    internal static int GetDirHashCode(char[] shortName)
    {
        DirectoryEntry de = default;
        if (shortName.Length == ShortNameEntryLength &&
            shortName[ShortNameMaxBaseName] != '.' &&
            shortName[ShortNameMaxBaseName - 1] != '.')
        {
            de.CopyShortNameEntry(shortName);
            return de.GetDirHashCode();
        }

        de.PackShortName(shortName);
        return de.GetDirHashCode();
    }

    internal readonly bool HasName(char[] name)
    {
        if (name.Length == ShortNameEntryLength &&
            name[ShortNameMaxBaseName] != '.' &&
            name[ShortNameMaxBaseName - 1] != '.')
        {
            return name00 == (byte)char.ToUpperInvariant(name[0]) &&
                   name01 == (byte)char.ToUpperInvariant(name[1]) &&
                   name02 == (byte)char.ToUpperInvariant(name[2]) &&
                   name03 == (byte)char.ToUpperInvariant(name[3]) &&
                   name04 == (byte)char.ToUpperInvariant(name[4]) &&
                   name05 == (byte)char.ToUpperInvariant(name[5]) &&
                   name06 == (byte)char.ToUpperInvariant(name[6]) &&
                   name07 == (byte)char.ToUpperInvariant(name[7]) &&
                   name08 == (byte)char.ToUpperInvariant(name[8]) &&
                   name09 == (byte)char.ToUpperInvariant(name[9]) &&
                   name10 == (byte)char.ToUpperInvariant(name[10]);
        }

        DirectoryEntry de = default;
        de.PackShortName(name);
        return name00 == de.name00 &&
               name01 == de.name01 &&
               name02 == de.name02 &&
               name03 == de.name03 &&
               name04 == de.name04 &&
               name05 == de.name05 &&
               name06 == de.name06 &&
               name07 == de.name07 &&
               name08 == de.name08 &&
               name09 == de.name09 &&
               name10 == de.name10;
    }
}
