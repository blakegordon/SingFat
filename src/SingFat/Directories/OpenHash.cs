// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/OpenHash.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using System.Diagnostics;

namespace SingFat.Directories;

/// <summary>
/// Port of Singularity's OpenHash open-addressing hashtable for FAT directories.
/// </summary>
internal sealed class OpenHash
{
    private struct Node
    {
        internal int Key;
        internal int Value;
    }

    internal const int MaxNodes = 65536;
    internal const int DefaultSize = 256;
    internal const int MaxKeyValue = 0x00ffffff;
    internal const int MaxKeyBits = 24;

    private const int RemovedKey = 0x40000000;
    private const int UnusedKey = 0;
    private const int UsedKeyBit = 0x20000000;

    private Node[] nodes;
    private int deadCount;

    private bool searchValid;
    private int searchAttempts;

    internal OpenHash(int initialSize)
    {
        Debug.Assert(initialSize is > 0 and < MaxNodes);
        initialSize = RoundUpPowerOfTwo(initialSize);

        nodes = new Node[initialSize];
        Count = 0;
        deadCount = 0;
        searchValid = false;
        searchAttempts = 0;
    }

    internal OpenHash()
        : this(DefaultSize)
    {
    }

    private int GrowThreshold => nodes.Length / 2;

    private int PackThreshold => nodes.Length / 4;

    internal int Capacity => nodes.Length;

    internal int Count { get; private set; }

    internal static bool IsPowerOfTwo(int n) => (n & (n - 1)) == 0 && n != 0;

    internal static int RoundUpPowerOfTwo(int n)
    {
        Debug.Assert(n >= 0);
        n--;
        n |= (n >> 1) | (n >> 2) | (n >> 4) | (n >> 8) | (n >> 16);
        return ++n;
    }

    private static int GetHash1(int key, int modulus) => key & (modulus - 1);

    private static int GetHash2(int key, int modulus)
    {
        key <<= 2;
        return 1 + (key & (modulus - 1));
    }

    private static int GetHash(int hash1, int hash2, int attempt, int modulus) =>
        (hash1 + (attempt * hash2)) & (modulus - 1);

    private static void CopyNodes(Node[] oldNodes, Node[] newNodes)
    {
        Debug.Assert(newNodes.Length >= oldNodes.Length);
        for (int i = 0; i < oldNodes.Length; i++)
        {
            if ((oldNodes[i].Key & UsedKeyBit) == UsedKeyBit)
            {
                int h1 = GetHash1(oldNodes[i].Key, newNodes.Length);
                int h2 = GetHash2(oldNodes[i].Key, newNodes.Length);
                int j;
                for (j = 0; j < newNodes.Length; j++)
                {
                    int index = GetHash(h1, h2, j, newNodes.Length);
                    if (newNodes[index].Key == UnusedKey)
                    {
                        newNodes[index].Key = oldNodes[i].Key;
                        newNodes[index].Value = oldNodes[i].Value;
                        break;
                    }
                }

                Debug.Assert(j != newNodes.Length);
            }
        }
    }

    private void ReallocateNodes(int size)
    {
        Debug.Assert(IsPowerOfTwo(size));
        var newNodes = new Node[size];
        CopyNodes(nodes, newNodes);
        nodes = newNodes;
        deadCount = 0;
    }

    internal bool Insert(int key, int value)
    {
        Debug.Assert(key is >= 0 and <= MaxKeyValue);
        key |= UsedKeyBit;
        searchValid = false;

        if (Count > GrowThreshold && nodes.Length < MaxNodes)
        {
            ReallocateNodes(2 * nodes.Length);
        }

        int h1 = GetHash1(key, nodes.Length);
        int h2 = GetHash2(key, nodes.Length);

        for (int i = 0; i < nodes.Length; i++)
        {
            int index = GetHash(h1, h2, i, nodes.Length);
            if (nodes[index].Key == UnusedKey)
            {
                nodes[index].Key = key;
                nodes[index].Value = value;
                Count++;
                return true;
            }

            if (nodes[index].Key == RemovedKey)
            {
                nodes[index].Key = key;
                nodes[index].Value = value;
                Count++;
                deadCount--;
                Debug.Assert(deadCount >= 0);
                return true;
            }
        }

        return false;
    }

    internal bool Remove(int key, int value)
    {
        Debug.Assert(key is >= 0 and <= MaxKeyValue);
        key |= UsedKeyBit;
        searchValid = false;

        int h1 = GetHash1(key, nodes.Length);
        int h2 = GetHash2(key, nodes.Length);
        for (int i = 0; i < nodes.Length; i++)
        {
            int index = GetHash(h1, h2, i, nodes.Length);
            if (nodes[index].Key == key && nodes[index].Value == value)
            {
                nodes[index].Key = RemovedKey;
                Count--;
                Debug.Assert(Count >= 0);
                deadCount++;
                if (deadCount > PackThreshold)
                {
                    ReallocateNodes(nodes.Length);
                }

                return true;
            }
        }

        return false;
    }

    internal void BeginSearch()
    {
        searchValid = true;
        searchAttempts = 0;
    }

    internal bool Search(int key, out int value)
    {
        Debug.Assert(key is >= 0 and <= MaxKeyValue);
        key |= UsedKeyBit;
        Debug.Assert(searchValid);

        int h1 = GetHash1(key, nodes.Length);
        int h2 = GetHash2(key, nodes.Length);

        for (int i = 0; i < nodes.Length; i++)
        {
            int index = GetHash(h1, h2, searchAttempts++, nodes.Length);
            if (nodes[index].Key == key)
            {
                value = nodes[index].Value;
                return true;
            }

            if (nodes[index].Key == UnusedKey)
            {
                break;
            }
        }

        searchValid = false;
        value = 0;
        return false;
    }
}
