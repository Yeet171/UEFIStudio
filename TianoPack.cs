// Provenance: port of UEFITool common/compression/tiano.cpp pack side (c) 2015 Nikolaj Schlej, BSD-2-Clause. See THIRD-PARTY-NOTICES.txt item 3.
// TianoPack.cs — C# port of UEFITool's Tiano / EFI 1.1 PACK side (UEFITool-src
// common/compression/tiano.cpp:352-1025: BitWriter, HuffmanWriter, MatchFinder,
// Packer, tianoCompress), completing Tiano.cs (unpack side, census-verified on the
// 20-ROM matrix). Cross-checked against the oracle: AMIBCP's TianoCompress.exe
// (v0.2 Build 2654, REA-decompiled) reproduces the factory framed streams
// byte-for-byte (970EX Setup section + PE-blob target).
//
// Byte-identity requirements — every quirk below is load-bearing:
//   - HuffmanWriter's tree/heap order gives equally-frequent symbols their codes in
//     EDK2's tools' order (tiano.cpp:375-376: "any other order gives other bytes").
//   - MatchFinder's radix-tree growth order decides WHICH of several equally-long
//     matches wins (tiano.cpp:512-514: "a simpler search would find other ones and
//     give other bytes").
//   - The 16KB buffer accounting (matchBufferSize bytes per match, 1 byte of flags
//     per 8 symbols) decides where blocks end.
//
// Format tables (tiano.cpp:64-77): EFI11 {distanceCountBits 4, windowBits 13,
// matchBufferSize 3, shortMatchReach 1<<13}; TIANO {5, 19, 5, 1<<11}. formatOf
// keys on EFI11 (anything else packs as TIANO).
using System.Numerics;

namespace BiosEditor;

static partial class Tiano
{
    // Pack-side constants (tiano.cpp:46,60,568,787) — names verified collision-free
    // against Tiano.cs.
    const int LongestGap = 3;      // tiano.cpp:60 LONGEST_GAP
    const int ByteBits = 8;        // tiano.cpp:46 BYTE_BITS
    const int LongMatch = 4;       // tiano.cpp:568 LONG_MATCH
    const int NoneNode = 0;        // tiano.cpp:568 NONE (parents[NONE] is a scratch slot)
    const int ByteValues = 256;    // tiano.cpp:568 BYTE_VALUES
    const int BufferSize = 16 * 1024;    // tiano.cpp:787 BUFFER_SIZE
    const int SymbolsPerFlags = 8;       // tiano.cpp:787 SYMBOLS_PER_FLAGS

    // tiano.cpp:64-72 — field order: distanceCountBits, windowBits, matchBufferSize, shortMatchReach
    readonly struct Format
    {
        public readonly int DistanceCountBits;
        public readonly int WindowBits;
        public readonly int MatchBufferSize;
        public readonly int ShortMatchReach;
        public Format(int distanceCountBits, int windowBits, int matchBufferSize, int shortMatchReach)
        {
            DistanceCountBits = distanceCountBits;
            WindowBits = windowBits;
            MatchBufferSize = matchBufferSize;
            ShortMatchReach = shortMatchReach;
        }
    }

    static readonly Format Efi11Format = new(4, 13, 3, 1 << 13);
    static readonly Format TianoFormat = new(5, 19, 5, 1 << 11);

    // tiano.cpp:74-77 formatOf — keys on EFI11, everything else packs as TIANO
    static Format FormatOf(int algorithm) =>
        algorithm == AlgorithmEfi11 ? Efi11Format : TianoFormat;

    // ---- MSB-first bit writer (tiano.cpp:355-373 BitWriter) ----
    sealed class BitWriter
    {
        ulong _pending;
        int _pendingBits;
        readonly List<byte> _bytes = new();

        public void Write(uint value, int count)
        {
            _pending = (_pending << count) | value;
            _pendingBits += count;
            while (_pendingBits >= 8)
            {
                _pendingBits -= 8;
                _bytes.Add((byte)(_pending >> _pendingBits));
            }
        }

        public byte[] Written => _bytes.ToArray();
    }

    // ---- Huffman encode (tiano.cpp:377-510 HuffmanWriter) ----
    sealed class HuffmanWriter
    {
        uint _onlySymbol;
        bool _hasOnlySymbol = true;
        readonly byte[] _lengths;
        readonly ushort[] _codes;
        readonly List<uint> _weights;                   // of the symbols, then of the inner nodes of the tree
        readonly List<uint> _heap = new();              // lightest first, index 0 isn't used
        readonly List<uint> _leaves;                    // symbols from the lightest one on
        readonly List<(uint First, uint Second)> _children; // of the inner nodes

        public HuffmanWriter(uint[] frequencies)
        {
            _lengths = new byte[frequencies.Length];
            _codes = new ushort[frequencies.Length];
            _weights = new List<uint>(frequencies);
            _leaves = new List<uint>();
            _children = new List<(uint, uint)>();
            _heap.Add(0);
            for (int symbol = 0; symbol < frequencies.Length; symbol++)
                if (frequencies[symbol] != 0)
                    _heap.Add((uint)symbol);
            if (_heap.Count <= 2)
            {
                _onlySymbol = _heap.Count == 2 ? _heap[1] : 0;
                return;
            }
            _hasOnlySymbol = false;
            BuildTree();
            SetCodes();
        }

        public bool UsesOneSymbol() => _hasOnlySymbol;
        public uint TheOnlySymbol() => _onlySymbol;
        public int Length(int symbol) => _lengths[symbol];

        // How many lengths there are up to the last symbol that is used
        public int UsedLengths()
        {
            int used = _lengths.Length;
            while (used > 0 && _lengths[used - 1] == 0) used--;
            return used;
        }

        public void Write(BitWriter bits, uint symbol) => bits.Write(_codes[symbol], _lengths[symbol]);

        void SiftDown(int index)
        {
            uint node = _heap[index];
            for (int child = 2 * index; child < _heap.Count; child = 2 * index)
            {
                if (child + 1 < _heap.Count && _weights[(int)_heap[child]] > _weights[(int)_heap[child + 1]])
                    child++;
                if (_weights[(int)node] <= _weights[(int)_heap[child]])
                    break;
                _heap[index] = _heap[child];
                index = child;
            }
            _heap[index] = node;
        }

        // Takes the two lightest nodes off and puts one with both of them back, until only the root is left
        void BuildTree()
        {
            for (int index = (_heap.Count - 1) / 2; index >= 1; index--)
                SiftDown(index);
            while (_heap.Count > 2)
            {
                uint first = _heap[1];
                _heap[1] = _heap[_heap.Count - 1];
                _heap.RemoveAt(_heap.Count - 1);
                SiftDown(1);
                uint second = _heap[1];
                AddLeaf(first);
                AddLeaf(second);
                _weights.Add(_weights[(int)first] + _weights[(int)second]);
                _children.Add((first, second));
                _heap[1] = (uint)_weights.Count - 1;
                SiftDown(1);
            }
        }

        void AddLeaf(uint node)
        {
            if (node < _lengths.Length)
                _leaves.Add(node);
        }

        void SetCodes()
        {
            uint[] counts = LengthCounts();
            int leaf = 0;
            for (int length = LongestCode; length > 0; length--)
                for (uint i = 0; i < counts[length]; i++)
                    _lengths[_leaves[leaf++]] = (byte)length;
            var next = new uint[LongestCode + 1];
            for (int length = 1; length < LongestCode; length++)
                next[length + 1] = (next[length] + counts[length]) << 1;
            for (int symbol = 0; symbol < _lengths.Length; symbol++)
            {
                if (_lengths[symbol] == 0)
                    continue;
                _codes[symbol] = (ushort)next[_lengths[symbol]];
                next[_lengths[symbol]]++;
            }
        }

        // How many codes of each length there are. The tree can be deeper than the
        // longest code, so the deepest symbols move up and shorter codes are split
        // until the code is complete again (tiano.cpp:483-484).
        uint[] LengthCounts()
        {
            var depths = new uint[_weights.Count];
            var counts = new uint[LongestCode + 1];
            for (int node = _weights.Count - 1; node >= _lengths.Length; node--)
            {
                var both = _children[node - _lengths.Length];
                depths[both.First] = depths[node] + 1;
                depths[both.Second] = depths[node] + 1;
            }
            uint space = 0;
            foreach (uint leaf in _leaves)
            {
                uint length = Math.Min(depths[leaf], (uint)LongestCode);
                counts[length]++;
                space += CompleteCode >> (int)length;
            }
            while (space > CompleteCode)
            {
                space--;
                int length = LongestCode - 1;
                while (counts[length] == 0)
                    length--;
                counts[LongestCode]--;
                counts[length]--;
                counts[length + 1] += 2;
            }
            return counts;
        }
    }

    // ---- match search (tiano.cpp:518-762 MatchFinder) ----
    // Finds the longest match before each position of the data, in a tree of all
    // strings that begin in the window. The text holds two windows: nodes from
    // windowSize on are the leaves (one for each position in its second half), the
    // ones below are inner nodes; the leaves' numbers are also the roots, one for
    // each first byte.
    sealed class MatchFinder
    {
        readonly byte[] _data;
        int _sourceOff;
        int _sourceLeft;
        readonly int _windowSize;
        readonly int _hashShift;   // spreads a node's children over half a window
        readonly byte[] _text;     // two windows + LONGEST_MATCH lookahead
        readonly int[] _levels;        // how many bytes the strings below a node share
        readonly int[] _childCounts;
        readonly int[] _positions;     // where the latest string below a node begins
        readonly byte[] _isCurrent;    // the position was passed on to the parent already
        readonly int[] _parents;
        readonly int[] _previous;      // the children with one hash value are a list
        readonly int[] _next;
        int _firstFree = 1;       // of the inner nodes, the others follow in next
        int _position;
        int _left;
        int _matchPosition;
        int _matchLength;

        public MatchFinder(byte[] data, int windowBits)
        {
            _data = data;
            _sourceLeft = data.Length;
            _windowSize = 1 << windowBits;
            _hashShift = windowBits - ByteBits - 1;
            _text = new byte[_windowSize * 2 + LongestMatch];
            _levels = new int[_windowSize + ByteValues];
            _childCounts = new int[_windowSize + ByteValues];
            _positions = new int[_windowSize + ByteValues];
            _isCurrent = new byte[_windowSize + ByteValues];
            _parents = new int[_windowSize * 2];
            _previous = new int[_windowSize * 2];
            for (int i = 0; i < _levels.Length; i++) _levels[i] = 1;
            Array.Fill(_positions, NoneNode);
            Array.Fill(_parents, NoneNode);
            Array.Fill(_previous, NoneNode);
            int nextLen = Hash(_windowSize - 1, ByteValues - 1) + _windowSize + 1;
            _next = new int[nextLen];
            Array.Fill(_next, NoneNode);
            _position = _windowSize;
            for (int node = 1; node < _windowSize - 1; node++)
                _next[node] = node + 1;
            Fill(_windowSize, _windowSize + LongestMatch);
            Insert();
            LimitLength();
        }

        public void Advance()
        {
            _left--;
            _position++;
            if (_position == _windowSize * 2)
            {
                // overlapping shift toward the front: Array.Copy is memmove-safe
                Array.Copy(_text, _windowSize, _text, 0, _windowSize + LongestMatch);
                Fill(_windowSize + LongestMatch, _windowSize);
                _position = _windowSize;
            }
            Remove();
            Insert();
        }

        // The text goes on behind the end of the data, a match doesn't
        public void LimitLength() => _matchLength = Math.Min(_matchLength, _left);

        public bool AtEnd() => _left <= 0;
        public uint Length() => (uint)_matchLength;
        // Debug accessors (packtest trace): data offsets of the finder state
        public int DbgPosition => _position - _windowSize;
        public int DbgMatchPosition => _matchPosition - _windowSize;
        public int DbgMatchLength => _matchLength;
        // How many bytes lie between the match and the position
        public uint Distance() => (uint)((_position - _matchPosition - 1) & (_windowSize - 1));
        public byte LastByte() => _text[_position - 1];

        int Hash(int node, int byteValue) => node + (byteValue << _hashShift) + _windowSize * 2;

        void Fill(int to, int size)
        {
            int count = Math.Min(size, _sourceLeft);
            Array.Copy(_data, _sourceOff, _text, to, count);
            _sourceOff += count;
            _sourceLeft -= count;
            _left += count;
        }

        // A position of the text that isn't before the current one is from one window earlier
        int InWindow(int textPosition) =>
            textPosition >= _position ? textPosition - _windowSize : textPosition;

        int Child(int node, byte byteValue)
        {
            int found = _next[Hash(node, byteValue)];
            // The end of the list stops the search
            _parents[NoneNode] = node;
            while (_parents[found] != node)
                found = _next[found];
            return found;
        }

        void AddChild(int node, byte byteValue, int added)
        {
            int list = Hash(node, byteValue);
            int following = _next[list];
            _next[list] = added;
            _next[added] = following;
            _previous[following] = added;
            _previous[added] = list;
            _parents[added] = node;
            _childCounts[node]++;
        }

        // Puts a node into the list of another one, in its place
        void Replace(int node, int by)
        {
            _next[_previous[node]] = by;
            _previous[by] = _previous[node];
            _previous[_next[node]] = by;
            _next[by] = _next[node];
            _parents[by] = _parents[node];
        }

        // Splits a node where its strings and the one at the position part
        void Split(int node)
        {
            int added = _firstFree;
            _firstFree = _next[added];
            _childCounts[added] = 0;
            Replace(node, added);
            _levels[added] = _matchLength;
            _positions[added] = _position;
            _isCurrent[added] = 0;
            AddChild(added, _text[_matchPosition + _matchLength], node);
            AddChild(added, _text[_position + _matchLength], _position);
        }

        void Insert()
        {
            int node, parent;
            if (_matchLength >= LongMatch)
            {
                // The string behind the first byte of a long match is in the tree,
                // the search goes on from there
                _matchLength--;
                node = (_matchPosition + 1) | _windowSize;
                parent = _parents[node];
                while (parent == NoneNode)
                {
                    node = _next[node];
                    parent = _parents[node];
                }
                while (_levels[parent] >= _matchLength)
                {
                    node = parent;
                    parent = _parents[parent];
                }
                int above = parent;
                while (_isCurrent[above] != 0)
                {
                    _positions[above] = _position;
                    _isCurrent[above] = 0;
                    above = _parents[above];
                }
                if (above < _windowSize)
                {
                    _positions[above] = _position;
                    _isCurrent[above] = 1;
                }
            }
            else
            {
                parent = _text[_position] + _windowSize;
                byte second = _text[_position + 1];
                node = Child(parent, second);
                if (node == NoneNode)
                {
                    AddChild(parent, second, _position);
                    _matchLength = 1;
                    return;
                }
                _matchLength = 2;
            }

            for (;;)
            {
                int level = LongestMatch;
                int latest = node;
                if (node < _windowSize)
                {
                    level = _levels[node];
                    latest = _positions[node];
                }
                _matchPosition = InWindow(latest);
                while (_matchLength < level)
                {
                    if (_text[_position + _matchLength] != _text[_matchPosition + _matchLength])
                    {
                        Split(node);
                        return;
                    }
                    _matchLength++;
                }
                if (_matchLength >= LongestMatch)
                    break;
                _positions[node] = _position;
                _isCurrent[node] = 0;
                parent = node;
                byte following = _text[_position + _matchLength];
                node = Child(parent, following);
                if (node == NoneNode)
                {
                    AddChild(parent, following, _position);
                    return;
                }
                _matchLength++;
            }

            // The same string again: the new position takes the place of the old one, which points to it
            Replace(node, _position);
            _parents[node] = NoneNode;
            _next[node] = _position;
        }

        // Takes the string out that the position had one window ago
        void Remove()
        {
            int parent = _parents[_position];
            if (parent == NoneNode)
                return;
            _next[_previous[_position]] = _next[_position];
            _previous[_next[_position]] = _previous[_position];
            _parents[_position] = NoneNode;
            if (parent >= _windowSize)
                return;
            _childCounts[parent]--;
            if (_childCounts[parent] > 1)
                return;

            // One child is left, it takes the place of its parent. Passes the latest
            // position on to the nodes above.
            int remaining = InWindow(_positions[parent]);
            int latest = remaining;
            int above = _parents[parent];
            while (_isCurrent[above] != 0)
            {
                latest = Math.Max(latest, InWindow(_positions[above]));
                _positions[above] = latest | _windowSize;
                _isCurrent[above] = 0;
                above = _parents[above];
            }
            if (above < _windowSize)
            {
                latest = Math.Max(latest, InWindow(_positions[above]));
                _positions[above] = latest | _windowSize;
                _isCurrent[above] = 1;
            }

            int only = Child(parent, _text[remaining + _levels[parent]]);
            _next[_previous[only]] = _next[only];
            _previous[_next[only]] = _previous[only];
            Replace(parent, only);
            _parents[parent] = NoneNode;
            _next[parent] = _firstFree;
            _firstFree = parent;
        }
    }

    // ---- block packer (tiano.cpp:765-970 Packer) ----
    sealed class Packer
    {
        // A symbol of a block, with the distance if it is a match
        readonly struct BlockSymbol
        {
            public readonly uint Symbol;
            public readonly uint Distance;
            public BlockSymbol(uint symbol, uint distance) { Symbol = symbol; Distance = distance; }
        }

        // A length value, with the bits that follow its code
        readonly struct LengthValue
        {
            public readonly uint Value;
            public readonly uint Extra;
            public readonly uint ExtraBits;
            public LengthValue(uint value, uint extra, uint extraBits)
            {
                Value = value;
                Extra = extra;
                ExtraBits = extraBits;
            }
        }

        readonly Format _format;
        readonly BitWriter _bits = new();
        readonly List<BlockSymbol> _block = new();
        uint _bufferSize;
        readonly uint[] _symbolFrequencies = new uint[SymbolCount];
        readonly uint[] _distanceFrequencies;

        public Packer(byte[] data, Format format)
        {
            _format = format;
            _distanceFrequencies = new uint[format.WindowBits + 1];
            PackData(data);
            WriteBlock();
            // Fills up the last byte, one more follows
            _bits.Write(0, ByteBits - 1);
            _bits.Write(0, ByteBits);
        }

        public byte[] Packed => _bits.Written;

        void PackData(byte[] data)
        {
            var finder = new MatchFinder(data, _format.WindowBits);
            while (!finder.AtEnd())
            {
                uint length = finder.Length();
                uint distance = finder.Distance();
                finder.Advance();
                finder.LimitLength();
                // A longer match at the next byte is better than this one
                bool isWorthIt = length >= ShortestMatch
                    && finder.Length() <= length
                    && (length > ShortestMatch || distance <= (uint)_format.ShortMatchReach);
                if (!isWorthIt)
                {
                    AddSymbol(finder.LastByte(), 0);
                    continue;
                }
                AddSymbol(MatchSymbols + length - ShortestMatch, distance);
                for (uint i = 1; i < length; i++)
                    finder.Advance();
                finder.LimitLength();
            }
        }

        // tiano.cpp:831-837 bitCount — the NUMBER OF BITS the value has (highest set
        // bit position + 1), NOT the population count: distance 6 has 3 bits, so the
        // decoder reconstructs it as (1 << 2) | 2 extra bits. PopCount would say 2.
        static int BitCount(uint value) => 32 - BitOperations.LeadingZeroCount(value);

        void AddSymbol(uint symbol, uint distance)
        {
            if (_block.Count % SymbolsPerFlags == 0)
            {
                if (_bufferSize >= (uint)(BufferSize - _format.MatchBufferSize * SymbolsPerFlags))
                    WriteBlock();
                _bufferSize++;
            }
            bool isMatch = symbol >= MatchSymbols;
            _block.Add(new BlockSymbol(symbol, distance));
            _bufferSize += isMatch ? (uint)_format.MatchBufferSize : 1u;
            _symbolFrequencies[symbol]++;
            if (isMatch)
            {
                int distanceBits = BitCount(distance);
                _distanceFrequencies[distanceBits]++;
            }
        }

        void WriteBlock()
        {
            var symbolCode = new HuffmanWriter(_symbolFrequencies);
            var distanceCode = new HuffmanWriter(_distanceFrequencies);
            _bits.Write((uint)_block.Count, BlockSizeBits);
            WriteSymbolLengths(symbolCode);
            WriteLengths(distanceCode, _format.DistanceCountBits, NoGap);
            for (int i = 0; i < _block.Count; i++)
            {
                symbolCode.Write(_bits, _block[i].Symbol);
                if (_block[i].Symbol < MatchSymbols)
                    continue;
                int count = BitCount(_block[i].Distance);
                distanceCode.Write(_bits, (uint)count);
                if (count > 1)
                    _bits.Write(_block[i].Distance & ((1u << (count - 1)) - 1), count - 1);
            }
            _block.Clear();
            _bufferSize = 0;
            Array.Clear(_symbolFrequencies, 0, _symbolFrequencies.Length);
            Array.Clear(_distanceFrequencies, 0, _distanceFrequencies.Length);
        }

        void WriteOnlySymbol(uint symbol, int countBits)
        {
            _bits.Write(0, countBits);
            _bits.Write(symbol, countBits);
        }

        void WriteLengths(HuffmanWriter code, int countBits, int gapIndex)
        {
            if (code.UsesOneSymbol())
            {
                WriteOnlySymbol(code.TheOnlySymbol(), countBits);
                return;
            }
            int used = code.UsedLengths();
            _bits.Write((uint)used, countBits);
            int index = 0;
            while (index < used)
            {
                int length = code.Length(index);
                if (length < LongCodeLength)
                    _bits.Write((uint)length, CodeLengthBits);
                else // All bits set but the last one
                    _bits.Write((uint)((1 << (length - CodeLengthBits)) - 2), length - CodeLengthBits);
                index++;
                if (index == gapIndex)
                {
                    while (index < gapIndex + LongestGap && code.Length(index) == 0)
                        index++;
                    _bits.Write((uint)(index - gapIndex), GapBits);
                }
            }
        }

        void WriteSymbolLengths(HuffmanWriter code)
        {
            if (code.UsesOneSymbol())
            {
                WriteOnlySymbol(0, LengthValueCountBits);
                WriteOnlySymbol(code.TheOnlySymbol(), SymbolCountBits);
                return;
            }
            List<LengthValue> values = LengthValuesOf(code);
            var frequencies = new uint[LengthValueCount];
            foreach (LengthValue v in values)
                frequencies[v.Value]++;
            var valueCode = new HuffmanWriter(frequencies);
            WriteLengths(valueCode, LengthValueCountBits, GapIndex);
            _bits.Write((uint)code.UsedLengths(), SymbolCountBits);
            foreach (LengthValue v in values)
            {
                valueCode.Write(_bits, v.Value);
                _bits.Write(v.Extra, (int)v.ExtraBits);
            }
        }

        static List<LengthValue> LengthValuesOf(HuffmanWriter code)
        {
            var values = new List<LengthValue>();
            int used = code.UsedLengths();
            int index = 0;
            while (index < used)
            {
                int length = code.Length(index);
                index++;
                if (length != 0)
                {
                    values.Add(new LengthValue((uint)(length + LengthValues), 0, 0));
                    continue;
                }
                int run = 1;
                while (index < used && code.Length(index) == 0)
                {
                    index++;
                    run++;
                }
                AddRun(values, run);
            }
            return values;
        }

        static void AddRun(List<LengthValue> values, int run)
        {
            var one = new LengthValue(UnusedOne, 0, 0);
            if (run >= ShortestLongRun)
            {
                values.Add(new LengthValue(UnusedLongRun, (uint)(run - ShortestLongRun), SymbolCountBits));
                return;
            }
            // A run between the short and the long ones takes one on its own in front
            if (run > LongestShortRun)
            {
                values.Add(one);
                run--;
            }
            if (run >= ShortestShortRun)
            {
                values.Add(new LengthValue(UnusedShortRun, (uint)(run - ShortestShortRun), ShortRunBits));
                return;
            }
            for (int i = 0; i < run; i++)
                values.Add(one);
        }
    }

    /// <summary>
    /// Debug (packtest trace): run the MatchFinder over data and print the state the
    /// packData loop would see at each position: len/mp = carried match length and
    /// match start (data offsets), dist = the distance the packer would encode.
    /// </summary>
    public static void TraceFinder(byte[] data, int windowBits, int count)
    {
        var finder = new MatchFinder(data, windowBits);
        for (int i = 0; i < count && !finder.AtEnd(); i++)
        {
            uint length = finder.Length();
            uint distance = finder.Distance();
            Console.WriteLine($"pos={finder.DbgPosition} len={finder.DbgMatchLength} mp={finder.DbgMatchPosition} dist={distance} last={finder.LastByte():X2}");
            finder.Advance();
            finder.LimitLength();
        }
    }

    /// <summary>
    /// Compress data (tiano.cpp:1020-1025 tianoCompress): 8-byte LE header
    /// [packedSize][unpackedSize] + the packed stream. algorithm: 0 = EFI1.1, 1 = Tiano.
    /// </summary>
    public static byte[] Pack(byte[] data, int algorithm)
    {
        byte[] packed = new Packer(data, FormatOf(algorithm)).Packed;
        var result = new byte[8 + packed.Length];
        result[0] = (byte)packed.Length;
        result[1] = (byte)(packed.Length >> 8);
        result[2] = (byte)(packed.Length >> 16);
        result[3] = (byte)(packed.Length >> 24);
        result[4] = (byte)data.Length;
        result[5] = (byte)(data.Length >> 8);
        result[6] = (byte)(data.Length >> 16);
        result[7] = (byte)(data.Length >> 24);
        Array.Copy(packed, 0, result, 8, packed.Length);
        return result;
    }
}