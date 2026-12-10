// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/LongDirectoryEntry.sg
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
/// Port of Singularity's 32-byte FAT Long File Name (LFN) directory entry structure.
/// </summary>
[StructLayout(LayoutKind.Explicit, Pack = 1, Size = (int)Length)]
internal struct LongDirectoryEntry
{
    internal const uint Length = 32;
    internal const int CharactersPerEntry = 13;
    internal const int MaxLongNameLength = 255;
    internal const int MaxShortNameAttempts = 1000000;

    private const byte LastLongEntryMask = 0x40;

    private const char TerminateFirst = char.MinValue;
    private const char TerminateOther = char.MaxValue;

    internal const int MaxBaseLength = DirectoryEntry.ShortNameMaxBaseName;
    internal const int MaxExtensionLength = DirectoryEntry.ShortNameMaxExtension;

    [FieldOffset(0)] private byte ordinal;
    [FieldOffset(1)] private ushort name00;
    [FieldOffset(3)] private ushort name01;
    [FieldOffset(5)] private ushort name02;
    [FieldOffset(7)] private ushort name03;
    [FieldOffset(9)] private ushort name04;
    [FieldOffset(11)] internal byte Attribute;
    [FieldOffset(12)] internal byte Type;
    [FieldOffset(14)] private ushort name05;
    [FieldOffset(16)] private ushort name06;
    [FieldOffset(18)] private ushort name07;
    [FieldOffset(20)] private ushort name08;
    [FieldOffset(22)] private ushort name09;
    [FieldOffset(24)] private ushort name10;
    [FieldOffset(26)] private ushort zero;
    [FieldOffset(28)] private ushort name11;
    [FieldOffset(30)] private ushort name12;

    private static char ReadChar(ushort raw) => (char)ByteOrder.LittleEndianToHost(raw);

    private static ushort WriteChar(char value) => ByteOrder.HostToLittleEndian(value);

    internal readonly bool IsLastEntry
    {
        get
        {
            Debug.Assert(IsValid);
            return (ordinal & LastLongEntryMask) == LastLongEntryMask;
        }
    }

    internal readonly bool IsValid =>
        (Attribute & DirectoryEntry.AttributeLongNameMask) == DirectoryEntry.AttributeLongName;

    internal readonly int GetNumberOfLongEntries()
    {
        Debug.Assert((ordinal & LastLongEntryMask) != 0);
        return ordinal & ~LastLongEntryMask;
    }

    internal readonly int GetPathLength()
    {
        Debug.Assert((ordinal & LastLongEntryMask) != 0);
        return ((ComponentNumber - 1) * CharactersPerEntry) + GetPathComponentLength();
    }

    internal readonly int ComponentNumber => ordinal & ~LastLongEntryMask;

    [field: FieldOffset(13)]
    internal byte Checksum { readonly get; private set; }

    internal readonly int GetPathComponentLength() =>
        ReadChar(name00) == TerminateFirst ? 0 :
        ReadChar(name01) == TerminateFirst ? 1 :
        ReadChar(name02) == TerminateFirst ? 2 :
        ReadChar(name03) == TerminateFirst ? 3 :
        ReadChar(name04) == TerminateFirst ? 4 :
        ReadChar(name05) == TerminateFirst ? 5 :
        ReadChar(name06) == TerminateFirst ? 6 :
        ReadChar(name07) == TerminateFirst ? 7 :
        ReadChar(name08) == TerminateFirst ? 8 :
        ReadChar(name09) == TerminateFirst ? 9 :
        ReadChar(name10) == TerminateFirst ? 10 :
        ReadChar(name11) == TerminateFirst ? 11 :
        ReadChar(name12) == TerminateFirst ? 12 : 13;

    internal readonly bool NameComponentMatches(char[] name) =>
        IsLastEntry ? MatchNameLast(name) : MatchName(name);

    private readonly bool MatchName(char[] name)
    {
        int nOffset = (ComponentNumber - 1) * CharactersPerEntry;
        return char.ToUpperInvariant(ReadChar(name00)) == char.ToUpperInvariant(name[nOffset + 0]) &&
               char.ToUpperInvariant(ReadChar(name01)) == char.ToUpperInvariant(name[nOffset + 1]) &&
               char.ToUpperInvariant(ReadChar(name02)) == char.ToUpperInvariant(name[nOffset + 2]) &&
               char.ToUpperInvariant(ReadChar(name03)) == char.ToUpperInvariant(name[nOffset + 3]) &&
               char.ToUpperInvariant(ReadChar(name04)) == char.ToUpperInvariant(name[nOffset + 4]) &&
               char.ToUpperInvariant(ReadChar(name05)) == char.ToUpperInvariant(name[nOffset + 5]) &&
               char.ToUpperInvariant(ReadChar(name06)) == char.ToUpperInvariant(name[nOffset + 6]) &&
               char.ToUpperInvariant(ReadChar(name07)) == char.ToUpperInvariant(name[nOffset + 7]) &&
               char.ToUpperInvariant(ReadChar(name08)) == char.ToUpperInvariant(name[nOffset + 8]) &&
               char.ToUpperInvariant(ReadChar(name09)) == char.ToUpperInvariant(name[nOffset + 9]) &&
               char.ToUpperInvariant(ReadChar(name10)) == char.ToUpperInvariant(name[nOffset + 10]) &&
               char.ToUpperInvariant(ReadChar(name11)) == char.ToUpperInvariant(name[nOffset + 11]) &&
               char.ToUpperInvariant(ReadChar(name12)) == char.ToUpperInvariant(name[nOffset + 12]);
    }

    private readonly bool MatchNameLast(char[] name)
    {
        int nOffset = (ComponentNumber - 1) * CharactersPerEntry;
        int todo = GetPathComponentLength();
        Debug.Assert(name.Length == nOffset + todo);
        switch (todo)
        {
            case 13:
                if (char.ToUpperInvariant(ReadChar(name12)) != char.ToUpperInvariant(name[nOffset + 12]))
                {
                    return false;
                }

                goto case 12;
            case 12:
                if (char.ToUpperInvariant(ReadChar(name11)) != char.ToUpperInvariant(name[nOffset + 11]))
                {
                    return false;
                }

                goto case 11;
            case 11:
                if (char.ToUpperInvariant(ReadChar(name10)) != char.ToUpperInvariant(name[nOffset + 10]))
                {
                    return false;
                }

                goto case 10;
            case 10:
                if (char.ToUpperInvariant(ReadChar(name09)) != char.ToUpperInvariant(name[nOffset + 9]))
                {
                    return false;
                }

                goto case 9;
            case 9:
                if (char.ToUpperInvariant(ReadChar(name08)) != char.ToUpperInvariant(name[nOffset + 8]))
                {
                    return false;
                }

                goto case 8;
            case 8:
                if (char.ToUpperInvariant(ReadChar(name07)) != char.ToUpperInvariant(name[nOffset + 7]))
                {
                    return false;
                }

                goto case 7;
            case 7:
                if (char.ToUpperInvariant(ReadChar(name06)) != char.ToUpperInvariant(name[nOffset + 6]))
                {
                    return false;
                }

                goto case 6;
            case 6:
                if (char.ToUpperInvariant(ReadChar(name05)) != char.ToUpperInvariant(name[nOffset + 5]))
                {
                    return false;
                }

                goto case 5;
            case 5:
                if (char.ToUpperInvariant(ReadChar(name04)) != char.ToUpperInvariant(name[nOffset + 4]))
                {
                    return false;
                }

                goto case 4;
            case 4:
                if (char.ToUpperInvariant(ReadChar(name03)) != char.ToUpperInvariant(name[nOffset + 3]))
                {
                    return false;
                }

                goto case 3;
            case 3:
                if (char.ToUpperInvariant(ReadChar(name02)) != char.ToUpperInvariant(name[nOffset + 2]))
                {
                    return false;
                }

                goto case 2;
            case 2:
                if (char.ToUpperInvariant(ReadChar(name01)) != char.ToUpperInvariant(name[nOffset + 1]))
                {
                    return false;
                }

                goto case 1;
            case 1:
                if (char.ToUpperInvariant(ReadChar(name00)) != char.ToUpperInvariant(name[nOffset]))
                {
                    return false;
                }

                break;
        }

        return true;
    }

    internal readonly void GetPathComponent(char[] longName, int offset)
    {
        switch (GetPathComponentLength())
        {
            case 13:
                longName[offset + 12] = ReadChar(name12);
                goto case 12;
            case 12:
                longName[offset + 11] = ReadChar(name11);
                goto case 11;
            case 11:
                longName[offset + 10] = ReadChar(name10);
                goto case 10;
            case 10:
                longName[offset + 9] = ReadChar(name09);
                goto case 9;
            case 9:
                longName[offset + 8] = ReadChar(name08);
                goto case 8;
            case 8:
                longName[offset + 7] = ReadChar(name07);
                goto case 7;
            case 7:
                longName[offset + 6] = ReadChar(name06);
                goto case 6;
            case 6:
                longName[offset + 5] = ReadChar(name05);
                goto case 5;
            case 5:
                longName[offset + 4] = ReadChar(name04);
                goto case 4;
            case 4:
                longName[offset + 3] = ReadChar(name03);
                goto case 3;
            case 3:
                longName[offset + 2] = ReadChar(name02);
                goto case 2;
            case 2:
                longName[offset + 1] = ReadChar(name01);
                goto case 1;
            case 1:
                longName[offset] = ReadChar(name00);
                break;
            case 0:
                break;
        }
    }

    internal readonly void GetPathComponent(char[] longName)
    {
        int offset = (ComponentNumber - 1) * CharactersPerEntry;
        GetPathComponent(longName, offset);
    }

    private void SetCharacters(char[] longName, int offset, int length)
    {
        Debug.Assert(length is > 0 and <= CharactersPerEntry);
        switch (length)
        {
            case 13:
                name12 = WriteChar(longName[offset + 12]);
                goto case 12;
            case 12:
                name11 = WriteChar(longName[offset + 11]);
                goto case 11;
            case 11:
                name10 = WriteChar(longName[offset + 10]);
                goto case 10;
            case 10:
                name09 = WriteChar(longName[offset + 9]);
                goto case 9;
            case 9:
                name08 = WriteChar(longName[offset + 8]);
                goto case 8;
            case 8:
                name07 = WriteChar(longName[offset + 7]);
                goto case 7;
            case 7:
                name06 = WriteChar(longName[offset + 6]);
                goto case 6;
            case 6:
                name05 = WriteChar(longName[offset + 5]);
                goto case 5;
            case 5:
                name04 = WriteChar(longName[offset + 4]);
                goto case 4;
            case 4:
                name03 = WriteChar(longName[offset + 3]);
                goto case 3;
            case 3:
                name02 = WriteChar(longName[offset + 2]);
                goto case 2;
            case 2:
                name01 = WriteChar(longName[offset + 1]);
                goto case 1;
            case 1:
                name00 = WriteChar(longName[offset]);
                break;
        }
    }

    private void PadCharacters(int length)
    {
        Debug.Assert(length is > 0 and < CharactersPerEntry);
        ushort v = WriteChar(TerminateFirst);
        ushort other = WriteChar(TerminateOther);
        switch (length)
        {
            case 12:
                name01 = v;
                v = other;
                goto case 11;
            case 11:
                name02 = v;
                v = other;
                goto case 10;
            case 10:
                name03 = v;
                v = other;
                goto case 9;
            case 9:
                name04 = v;
                v = other;
                goto case 8;
            case 8:
                name05 = v;
                v = other;
                goto case 7;
            case 7:
                name06 = v;
                v = other;
                goto case 6;
            case 6:
                name07 = v;
                v = other;
                goto case 5;
            case 5:
                name08 = v;
                v = other;
                goto case 4;
            case 4:
                name09 = v;
                v = other;
                goto case 3;
            case 3:
                name10 = v;
                v = other;
                goto case 2;
            case 2:
                name11 = v;
                v = other;
                goto case 1;
            case 1:
                name12 = v;
                break;
        }
    }

    internal void SetNameComponent(int entryOrdinal, int maxOrdinal, char[] longName, byte shortNameChecksum)
    {
        Debug.Assert(entryOrdinal >= 1 && entryOrdinal <= maxOrdinal);
        Debug.Assert(maxOrdinal >= 1);

        Attribute = DirectoryEntry.AttributeLongName;
        Type = 0;
        Checksum = shortNameChecksum;
        zero = 0;

        int offset = (entryOrdinal - 1) * CharactersPerEntry;
        int length = longName.Length - offset;

        if (entryOrdinal == maxOrdinal)
        {
            entryOrdinal |= LastLongEntryMask;
        }

        ordinal = (byte)entryOrdinal;

        if (length >= CharactersPerEntry)
        {
            SetCharacters(longName, offset, CharactersPerEntry);
        }
        else
        {
            Debug.Assert(length > 0);
            SetCharacters(longName, offset, length);
            PadCharacters(CharactersPerEntry - length);
        }
    }

    internal static byte ComputeChecksum(char[] shortName)
    {
        Debug.Assert(shortName.Length == MaxBaseLength + MaxExtensionLength);
        byte sum = 0;
        for (int i = 0; i < MaxBaseLength + MaxExtensionLength; i++)
        {
            int tmp = ((sum & 1) << 7) + (sum >> 1);
            tmp += shortName[i];
            sum = unchecked((byte)tmp);
        }

        return sum;
    }

    private static void GetLongNameBounds(char[] longName, out int start, out int length)
    {
        start = 0;
        while (start < longName.Length && longName[start] == ' ')
        {
            start++;
        }

        int end = longName.Length - 1;
        while (end >= 0 && (longName[end] == ' ' || longName[end] == '.'))
        {
            end--;
        }

        length = end - start + 1;
    }

    // Original bug (LongDirectoryEntry.sg, GetExtensionStart): returned an index relative to 0 instead of adding the
    // 'start' offset, so extensions were mis-detected for names not starting at index 0.
    private static int GetExtensionStart(char[] name, int start, int length)
    {
        int extension = start + length - 1;
        while (extension >= start)
        {
            if (name[extension] == '.')
            {
                return extension + 1;
            }

            extension--;
        }

        return -1;
    }

    internal static bool ValidLongNameCharacter(char c) =>
        c is '.' or '+' or ',' or ';' or '=' or '[' or ']' or > (char)0x7F ||
        DirectoryEntry.ValidShortNameCharacter(c);

    internal static bool ValidName(char[] longName)
    {
        GetLongNameBounds(longName, out _, out int length);
        if (length is <= 0 or > MaxLongNameLength)
        {
            return false;
        }

        for (int i = 0; i < longName.Length; i++)
        {
            if (!ValidLongNameCharacter(longName[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static void MapLongToShort(char input, out char output)
    {
        char c = char.ToUpperInvariant(input);
        output = DirectoryEntry.ValidShortNameCharacter(c) ? c : '_';
    }

    private static void CopyLongToShort(
        char[] src,
        int srcStart,
        int srcLength,
        char[] dst,
        int dstStart,
        int dstLength,
        out int dstUsed)
    {
        Debug.Assert(srcStart >= 0 && srcStart <= src.Length);
        Debug.Assert(srcLength >= 0 && srcStart + srcLength <= src.Length);
        Debug.Assert(dstStart >= 0 && dstStart < dst.Length);
        Debug.Assert(dstLength >= 0 && dstStart + dstLength <= dst.Length);

        while (srcLength != 0 && (src[srcStart] == '.' || src[srcStart] == ' '))
        {
            srcStart++;
            srcLength--;
        }

        dstUsed = 0;
        for (int i = 0; i < srcLength && dstUsed < dstLength; i++)
        {
            if (src[srcStart + i] == ' ')
            {
                continue;
            }

            MapLongToShort(src[srcStart + i], out dst[dstStart + dstUsed]);
            dstUsed++;
        }
    }

    private static void WriteNumericTail(char[] shortName, int baseNameLength, int attempt)
    {
        int tailWidth = (int)Math.Log10(attempt) + 2;
        int index = Math.Min(baseNameLength + tailWidth, DirectoryEntry.ShortNameMaxBaseName) - 1;

        while (attempt > 0)
        {
            shortName[index] = (char)('0' + (attempt % 10));
            attempt /= 10;
            index--;
        }

        shortName[index] = '~';
    }

    internal static void WriteShortNameEntry(char[] longName, int attempt, char[] shortName)
    {
        Debug.Assert(longName.Length > 0);
        Debug.Assert(shortName.Length == DirectoryEntry.ShortNameEntryLength);
        Debug.Assert(attempt is >= 1 and < MaxShortNameAttempts);
        Debug.Assert(ValidName(longName));

        Array.Fill(shortName, ' ');

        GetLongNameBounds(longName, out int longNameStart, out int longNameLength);
        int extensionStart = GetExtensionStart(longName, longNameStart, longNameLength);

        int baseUsed;
        if (extensionStart > longNameStart)
        {
            CopyLongToShort(
                longName,
                longNameStart,
                extensionStart - longNameStart - 1,
                shortName,
                0,
                DirectoryEntry.ShortNameMaxBaseName,
                out baseUsed);

            CopyLongToShort(
                longName,
                extensionStart,
                longNameStart + longNameLength - extensionStart,
                shortName,
                DirectoryEntry.ShortNameMaxBaseName,
                DirectoryEntry.ShortNameMaxExtension,
                out _);
        }
        else
        {
            CopyLongToShort(
                longName,
                longNameStart,
                longNameLength,
                shortName,
                0,
                DirectoryEntry.ShortNameMaxBaseName,
                out baseUsed);
        }

        WriteNumericTail(shortName, baseUsed, attempt);
    }

    private const int HiBitMask = 1 << (DHashtable.MaxKeyBits - 1);

    private static int Hop(int v) =>
        (v << 1) | ((v & HiBitMask) >> (DHashtable.MaxKeyBits - 1));

    internal readonly int GetDirHashCode(int sum, int length)
    {
        Debug.Assert(length is > 0 and <= CharactersPerEntry);
        switch (length)
        {
            case 13:
                sum = (Hop(sum) + char.ToUpperInvariant(ReadChar(name12))) & DHashtable.MaxKeyValue;
                goto case 12;
            case 12:
                sum = (Hop(sum) + char.ToUpperInvariant(ReadChar(name11))) & DHashtable.MaxKeyValue;
                goto case 11;
            case 11:
                sum = (Hop(sum) + char.ToUpperInvariant(ReadChar(name10))) & DHashtable.MaxKeyValue;
                goto case 10;
            case 10:
                sum = (Hop(sum) + char.ToUpperInvariant(ReadChar(name09))) & DHashtable.MaxKeyValue;
                goto case 9;
            case 9:
                sum = (Hop(sum) + char.ToUpperInvariant(ReadChar(name08))) & DHashtable.MaxKeyValue;
                goto case 8;
            case 8:
                sum = (Hop(sum) + char.ToUpperInvariant(ReadChar(name07))) & DHashtable.MaxKeyValue;
                goto case 7;
            case 7:
                sum = (Hop(sum) + char.ToUpperInvariant(ReadChar(name06))) & DHashtable.MaxKeyValue;
                goto case 6;
            case 6:
                sum = (Hop(sum) + char.ToUpperInvariant(ReadChar(name05))) & DHashtable.MaxKeyValue;
                goto case 5;
            case 5:
                sum = (Hop(sum) + char.ToUpperInvariant(ReadChar(name04))) & DHashtable.MaxKeyValue;
                goto case 4;
            case 4:
                sum = (Hop(sum) + char.ToUpperInvariant(ReadChar(name03))) & DHashtable.MaxKeyValue;
                goto case 3;
            case 3:
                sum = (Hop(sum) + char.ToUpperInvariant(ReadChar(name02))) & DHashtable.MaxKeyValue;
                goto case 2;
            case 2:
                sum = (Hop(sum) + char.ToUpperInvariant(ReadChar(name01))) & DHashtable.MaxKeyValue;
                goto case 1;
            case 1:
                sum = (Hop(sum) + char.ToUpperInvariant(ReadChar(name00))) & DHashtable.MaxKeyValue;
                break;
        }

        return sum;
    }

    internal static int GetDirHashCode(char[] longName)
    {
        GetLongNameBounds(longName, out int start, out int length);

        int sum = 0;
        for (int i = start + length - 1; i >= start; i--)
        {
            sum = (Hop(sum) + char.ToUpperInvariant(longName[i])) & DHashtable.MaxKeyValue;
        }

        return sum;
    }
}
