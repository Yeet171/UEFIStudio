// Provenance: port of UEFITool common/compression/tiano.cpp (c) 2015 Nikolaj Schlej, BSD-2-Clause. See THIRD-PARTY-NOTICES.txt item 3.
// Tiano.cs — C# port of UEFITool's Tiano / EFI 1.1 UNPACK side (common/compression/tiano.cpp),
// ported via the verified Python prototype C:\ai\uefitool\diag\tiano.py (census-verified on the
// 20-ROM sample matrix: 179 Tiano + 79 EFI1.1 sections, byte-exact vs UEFIExtract reports).
//
// Decodes:
//   - type-0x01 Compressed sections with ctype=1 (EFI_STANDARD):
//       [ulen u32][ctype u8][packedSize u32][dataSize u32][packed...]
//   - A31280AD GUID-defined compressed sections (body = the 8+ bytes after DataOffset).
//
// Format detection (tiano.cpp findAlgorithm): try both formats
// (EFI1.1: 4-bit distance count field / 8KB window; Tiano: 5-bit / 512KB), pick the one
// that is undamaged; tie-break on "ends like packed" (packer leaves 8..15 bits); both
// damaged -> the one that got further; both fit with no signal -> the re-pack test
// (tiano.cpp:990-992: the format whose Pack reproduces the stream wins, Tiano otherwise).
//
// Pack side: TianoPack.cs (BitWriter/HuffmanWriter/MatchFinder/Packer/tianoCompress),
// ported from tiano.cpp:352-1025 and oracle-checked against AMIBCP's TianoCompress.exe
// (v0.2 Build 2654): byte-identical re-encode, which is what lets RomWriter save ROMs
// whose target section is Tiano/EFI11 (the 970EX fix).
//
// Public surface:
//   Tiano.Decompress(byte[] rom, int pay, int secEnd, out int algorithm, out string? damage)
//     pay    - offset of the 8-byte EFI-standard header (packedSize/dataSize)
//     secEnd - end offset of the section (stream may be shorter than secEnd - pay)
//     algorithm - 0 = EFI1.1, 1 = Tiano (re-pack test resolves ambiguity)
//     damage    - null when the stream unpacked cleanly
//     returns null only when the header is unreadable or nothing unpacked at all.
//   Tiano.Pack(byte[] data, int algorithm)  (TianoPack.cs)
//     returns the 8-byte LE header [packedSize][unpackedSize] + packed stream.
using System;
using System.Text;

namespace BiosEditor;

static partial class Tiano
{
    public const int AlgorithmEfi11 = 0;
    public const int AlgorithmTiano = 1;

    const int MatchSymbols = 256;
    const int ShortestMatch = 3;
    const int LongestMatch = 256;
    const int SymbolCount = MatchSymbols + LongestMatch - ShortestMatch + 1; // 510

    const int LengthValueCount = 19;
    const int UnusedOne = 0;
    const int UnusedShortRun = 1;
    const int UnusedLongRun = 2;
    const int LengthValues = 2;
    const int ShortRunBits = 4;
    const int ShortestShortRun = 3;
    const int LongestShortRun = 18;
    const int ShortestLongRun = 20;

    const int LongestCode = 16;
    const uint CompleteCode = 1u << LongestCode;

    const int BlockSizeBits = 16;
    const int LengthValueCountBits = 5;
    const int SymbolCountBits = 9;

    const int CodeLengthBits = 3;
    const int LongCodeLength = 7;
    const int GapIndex = 3;
    const int GapBits = 2;
    const int NoGap = -1; // NO_GAP sentinel (0xFFFFFFFF): never equals a real index

    // (distanceCountBits, windowBits) — only distanceCountBits affects unpacking
    const int Efi11DistBits = 4;
    const int TianoDistBits = 5;

    sealed class TianoFormatException : Exception
    {
        public TianoFormatException(string message) : base(message) { }
    }

    // ---- MSB-first bit reader; zeros past the end of the data (tiano.cpp BitReader) ----
    sealed class BitReader
    {
        readonly byte[] _d;
        readonly int _n;
        int _bit;

        public BitReader(byte[] d, int off, int len) { _d = d; _off = off; _n = len; }
        readonly int _off;

        public int Peek(int count)
        {
            // at most 16 bits; mirrors C++: 3 bytes from bit/8, concatenated big-endian
            int first = _bit >> 3;
            uint val = 0;
            for (int i = 0; i < 3; i++)
            {
                int idx = first + i;
                byte nxt = idx < _n ? _d[_off + idx] : (byte)0;
                val = (val << 8) | nxt;
            }
            return (int)((val >> (24 - (_bit & 7) - count)) & ((1u << count) - 1));
        }

        public int Read(int count)
        {
            if (count > 16)
            {
                int high = Read(count - 16);
                return (high << 16) | Read(16);
            }
            int value = Peek(count);
            _bit += count;
            return value;
        }

        public void Skip(int count) { _bit += count; }

        public bool PastEnd => _bit > _n * 8;
        public int BitsLeft => PastEnd ? 0 : _n * 8 - _bit;
    }

    // ---- canonical Huffman decode (tiano.cpp HuffmanReader, unpack side) ----
    sealed class HuffmanReader
    {
        public int Only = -1; // >=0 means single-symbol mode
        int[] _lengths = new int[0];
        readonly int[] _firstCode = new int[LongestCode + 1];
        readonly int[] _firstIndex = new int[LongestCode + 1];
        readonly int[] _codesEnd = new int[LongestCode + 1];
        int[] _ordered = new int[0];

        public void SetOnly(int symbol) { Only = symbol; }

        // Returns false if the code is incomplete (not every bit pattern has meaning).
        public bool SetLengths(int[] lengths)
        {
            Only = -1;
            var counts = new int[LongestCode + 1];
            foreach (int L in lengths) counts[L]++;
            int code = 0, index = 0;
            for (int L = 1; L <= LongestCode; L++)
            {
                code <<= 1;
                _firstCode[L] = code;
                _firstIndex[L] = index;
                code += counts[L];
                index += counts[L];
                _codesEnd[L] = code << (LongestCode - L);
            }
            if (code != CompleteCode) return false;
            _lengths = lengths;
            _ordered = new int[index];
            var nxt = new int[LongestCode + 1];
            Array.Copy(_firstIndex, nxt, _firstIndex.Length);
            for (int sym = 0; sym < lengths.Length; sym++)
            {
                int L = lengths[sym];
                if (L == 0) continue;
                _ordered[nxt[L]++] = sym;
            }
            return true;
        }

        public int Read(BitReader bits)
        {
            if (Only >= 0) return Only;
            int ahead = bits.Peek(LongestCode);
            // canonical decode: first length whose code-space end is above 'ahead'
            int L = 1;
            while (L <= LongestCode && ahead >= _codesEnd[L]) L++;
            if (L > LongestCode)
                throw new TianoFormatException("code is incomplete (decoded past 16 bits)");
            int sym = _ordered[_firstIndex[L] + (ahead >> (LongestCode - L)) - _firstCode[L]];
            bits.Skip(L);
            return sym;
        }
    }

    // ---- unpacks one stream in one format; stops at first damage, keeps partial data ----
    sealed class Unpacker
    {
        readonly BitReader _bits;
        readonly int _dataSize;
        readonly byte[] _bytes;
        int _len;
        public string? Damage;
        readonly int _distCountBits;
        readonly HuffmanReader _lengthValues = new();
        readonly HuffmanReader _symbols = new();
        readonly HuffmanReader _distances = new();

        public Unpacker(byte[] stream, int off, int len, int dataSize, int distCountBits)
        {
            _distCountBits = distCountBits;
            _bits = new BitReader(stream, off, len);
            _dataSize = dataSize;
            _bytes = new byte[dataSize];
            while (_len < dataSize && Damage == null) UnpackBlock();
        }

        public byte[] Data => _bytes;
        public int Length => _len;

        // packer fills up the last byte with zeros and adds one more byte
        public bool EndsLikePacked()
        {
            int left = _bits.BitsLeft;
            return 8 <= left && left < 16;
        }

        void UnpackBlock()
        {
            int left = _bits.Read(BlockSizeBits);
            if (left == 0) { Damage = "a block is empty"; return; }
            if (!ReadLengths(_lengthValues, LengthValueCount, LengthValueCountBits, GapIndex)
                || !ReadSymbolLengths()
                || !ReadLengths(_distances, (1 << _distCountBits) - 1, _distCountBits, NoGap))
                return;
            while (left > 0 && _len < _dataSize && Damage == null)
            {
                int symbol = _symbols.Read(_bits);
                left--;
                if (symbol < MatchSymbols) _bytes[_len++] = (byte)symbol;
                else CopyMatch(symbol - MatchSymbols + ShortestMatch);
            }
            if (Damage == null && _bits.PastEnd) Damage = "the codes go on past the end";
            if (Damage == null && left > 0) Damage = "a block goes on past the end of the data";
        }

        void CopyMatch(int length)
        {
            // code = number of bits the distance has; first of them always set
            int distance = _distances.Read(_bits);
            if (distance > 1) distance = (1 << (distance - 1)) | _bits.Read(distance - 1);
            if (distance >= _len) { Damage = "a match begins before the data"; return; }
            if (length > _dataSize - _len)
            {
                Damage = "a match goes on past the end of the data";
                length = _dataSize - _len;
            }
            // a match may reach into its own copy: byte by byte
            int start = _len - distance - 1;
            for (int i = 0; i < length; i++) _bytes[_len + i] = _bytes[start + i];
            _len += length;
        }

        bool ReadLengths(HuffmanReader code, int count, int countBits, int gapIndex)
        {
            int used = _bits.Read(countBits);
            if (used == 0)
            {
                int symbol = _bits.Read(countBits);
                if (symbol >= count) { Damage = "a code has an unknown symbol"; return false; }
                code.SetOnly(symbol);
                return true;
            }
            if (used > count) { Damage = "a code has too many lengths"; return false; }
            var lengths = new int[count];
            int index = 0;
            while (index < used)
            {
                int length = _bits.Read(CodeLengthBits);
                while (length >= LongCodeLength && _bits.Read(1) != 0)
                {
                    length++;
                    if (length > LongestCode) { Damage = "a code is too long"; return false; }
                }
                if (index >= count) { Damage = "a code has too many lengths"; return false; }
                lengths[index++] = length;
                if (index == gapIndex) index += _bits.Read(GapBits);
            }
            return SetLengths(code, lengths);
        }

        bool ReadSymbolLengths()
        {
            int used = _bits.Read(SymbolCountBits);
            if (used == 0)
            {
                int symbol = _bits.Read(SymbolCountBits);
                if (symbol >= SymbolCount) { Damage = "a code has an unknown symbol"; return false; }
                _symbols.SetOnly(symbol);
                return true;
            }
            if (used > SymbolCount) { Damage = "a code has too many lengths"; return false; }
            var lengths = new int[SymbolCount];
            int index = 0;
            while (index < used)
            {
                int value = _lengthValues.Read(_bits);
                if (value == UnusedOne) index += 1;
                else if (value == UnusedShortRun) index += ShortestShortRun + _bits.Read(ShortRunBits);
                else if (value == UnusedLongRun) index += ShortestLongRun + _bits.Read(SymbolCountBits);
                else
                {
                    if (index >= SymbolCount) { Damage = "a code has too many lengths"; return false; }
                    lengths[index] = value - LengthValues;
                    index++;
                }
            }
            if (index > used) { Damage = "a code has too many lengths"; return false; }
            return SetLengths(_symbols, lengths);
        }

        bool SetLengths(HuffmanReader code, int[] lengths)
        {
            if (code.SetLengths(lengths)) return true;
            Damage = "a code is incomplete";
            return false;
        }
    }

    /// <summary>
    /// Decompress one EFI-standard (ctype=1) or A31280AD stream.
    /// algorithm: 0 = EFI1.1, 1 = Tiano (ambiguity resolved by the re-pack test, so
    /// -1 is never returned).
    /// damage: null = clean. outLen = valid prefix length of the returned buffer
    /// (the buffer itself is always dataSize bytes; on damage the tail is zeros).
    /// Returns null only on unreadable header / nothing unpacked.
    /// </summary>
    public static byte[]? Decompress(byte[] rom, int pay, int secEnd,
                                     out int algorithm, out string? damage, out int outLen)
    {
        algorithm = AlgorithmEfi11;
        damage = null;
        outLen = 0;
        int avail = Math.Min(secEnd, rom.Length) - pay;
        if (avail < 8) { damage = "stream shorter than header"; return null; }
        uint packedSize = (uint)(rom[pay] | (rom[pay + 1] << 8) | (rom[pay + 2] << 16) | (rom[pay + 3] << 24));
        uint dataSize = (uint)(rom[pay + 4] | (rom[pay + 5] << 8) | (rom[pay + 6] << 16) | ((uint)rom[pay + 7] << 24));
        if (packedSize > (uint)(avail - 8) || dataSize > 0x7FFFFFFF)
        {
            damage = $"bad header: packed={packedSize} dataSize={dataSize} avail={avail - 8}";
            return null;
        }
        int dataLen = (int)dataSize;
        int packedOff = pay + 8;
        var tiano = new Unpacker(rom, packedOff, (int)packedSize, dataLen, TianoDistBits);
        var efi11 = new Unpacker(rom, packedOff, (int)packedSize, dataLen, Efi11DistBits);

        bool fitsT = tiano.Damage == null;
        bool fitsE = efi11.Damage == null;
        if (fitsT != fitsE)
            algorithm = fitsT ? AlgorithmTiano : AlgorithmEfi11;
        else if (fitsT && fitsE && tiano.EndsLikePacked() != efi11.EndsLikePacked())
            algorithm = tiano.EndsLikePacked() ? AlgorithmTiano : AlgorithmEfi11;
        else if (!fitsT && !fitsE)
            // damaged in both: its own format gets further (tiano.cpp findAlgorithm)
            algorithm = efi11.Length > tiano.Length ? AlgorithmEfi11 : AlgorithmTiano;
        else
        {
            // both fit, no tiebreak signal: the re-pack test (tiano.cpp findAlgorithm:990-992) -
            // packing the data again gives the same framed stream only in its own format
            int framedLen = 8 + (int)packedSize;
            var orig = new byte[framedLen];
            Array.Copy(rom, pay, orig, 0, framedLen);
            byte[] pt = Pack(tiano.Data, AlgorithmTiano);
            byte[] pe = Pack(efi11.Data, AlgorithmEfi11);
            bool tMatches = pt.Length == framedLen && pt.AsSpan(8).SequenceEqual(orig.AsSpan(8));
            bool eMatches = pe.Length == framedLen && pe.AsSpan(8).SequenceEqual(orig.AsSpan(8));
            algorithm = !tMatches && eMatches ? AlgorithmEfi11 : AlgorithmTiano;
        }

        var found = algorithm == AlgorithmEfi11 ? efi11 : tiano;
        damage = found.Damage;
        if (found.Damage != null && found.Length == 0)
        {
            damage = $"nothing unpacked; damage: {found.Damage}";
            return null;
        }
        if (found.Length != dataLen)
        {
            // short output: caller (FfWalker) compares against ulen; report via damage
            damage = (damage == null ? "" : damage + "; ") + $"short: got {found.Length:X} want {dataLen:X}";
        }
        outLen = found.Length;
        return found.Data;
    }
}