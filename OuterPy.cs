// OuterPy.cs — python liblzma fallback for the OUTER stream (RomWriter step 6, branch d).
//
// The factory-exact C# encoder (Lzma7zEnc) is required for INNER image surgery, but for
// the outer stream python's liblzma compresses ~34 KB better on the Z890 (7,002,432 vs
// 7,036,761 marked), which is the difference between GROWN+shift (FLOP-4F risk: stale
// vendor u32 refs) and gap mode with zero movement. V12b — python marked outer + FF gap,
// everything else stock bytes — BOOTED and showed the purple background (md5 687fa182,
// hardware-confirmed 2026-12-19). This wraps that exact recipe:
//
//   lzma.compress(blob, FORMAT_RAW, FILTER_LZMA1 lc/lp/pb/dic from the section header)
//   -> end-marked stream -> [props][dict LE32][usize LE64][stream] framed header, built
//   byte-faithfully (dic copied raw from the original header, no kDictMask rounding).
//
// The embedded script verifies before C# trusts the bytes: capped decode == blob, and an
// uncapped decode must reach eof (end marker present — the gap-mode decoder contract).
// Python discovery: python, python3, py — probed once per process, cached.

namespace BiosEditor;

using System.Diagnostics;
using System.IO;

static class OuterPy
{
    const string Script =
        "import sys, lzma\n" +
        "blobp, streamp = sys.argv[1], sys.argv[2]\n" +
        "lc, lp, pb, dic = int(sys.argv[3]), int(sys.argv[4]), int(sys.argv[5]), int(sys.argv[6])\n" +
        "blob = open(blobp, 'rb').read()\n" +
        "filt = [{'id': lzma.FILTER_LZMA1, 'lc': lc, 'lp': lp, 'pb': pb, 'dict_size': dic}]\n" +
        "stream = lzma.compress(blob, format=lzma.FORMAT_RAW, filters=filt)\n" +
        "open(streamp, 'wb').write(stream)\n" +
        "d = lzma.LZMADecompressor(format=lzma.FORMAT_RAW, filters=filt)\n" +
        "out = d.decompress(stream, max_length=len(blob))\n" +
        "if out != blob:\n" +
        "    print('MISMATCH', len(out)); sys.exit(2)\n" +
        "d2 = lzma.LZMADecompressor(format=lzma.FORMAT_RAW, filters=filt)\n" +
        "d2.decompress(stream)\n" +
        "if not d2.eof:\n" +
        "    print('NOMARK'); sys.exit(3)\n" +
        "print('OK', len(stream))\n";

    static string[]? _py;      // cached: [exe, prefixArgs...] — null = not probed yet
    static bool _probed;
    static string _probeLog = "";

    /// <summary>Try to encode the whole blob with python liblzma. framed = 13-byte header +
    /// end-marked stream; succeeds only when framed.Length <= maxFramed AND the script's
    /// self-verification passed. Never throws.</summary>
    public static bool TryEncode(byte[] blob, int lc, int lp, int pb, uint dic, int maxFramed,
        out byte[] framed, out string note)
    {
        framed = Array.Empty<byte>();
        note = "";
        string[]? py = FindPython();
        if (py == null) { note = "python not found (" + _probeLog + ")"; return false; }
        string dir = Path.Combine(Path.GetTempPath(), "bioseditor-outer-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(dir);
            string blobF = Path.Combine(dir, "blob.bin");
            string scriptF = Path.Combine(dir, "outer.py");
            string streamF = Path.Combine(dir, "stream.bin");
            File.WriteAllBytes(blobF, blob);
            File.WriteAllText(scriptF, Script);
            var psi = new ProcessStartInfo
            {
                FileName = py[0],
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            for (int i = 1; i < py.Length; i++) psi.ArgumentList.Add(py[i]);
            psi.ArgumentList.Add(scriptF);
            psi.ArgumentList.Add(blobF);
            psi.ArgumentList.Add(streamF);
            psi.ArgumentList.Add(lc.ToString());
            psi.ArgumentList.Add(lp.ToString());
            psi.ArgumentList.Add(pb.ToString());
            psi.ArgumentList.Add(dic.ToString());
            using var p = Process.Start(psi);
            if (p == null) { note = "Process.Start returned null"; return false; }
            string so = p.StandardOutput.ReadToEnd();
            string se = p.StandardError.ReadToEnd();
            if (!p.WaitForExit(300_000)) { try { p.Kill(true); } catch { } note = "python timed out (300 s)"; return false; }
            if (p.ExitCode != 0 || !File.Exists(streamF))
            {
                string tail = (se.Length > 300 ? se[^300..] : se).Trim();
                note = $"python exit {p.ExitCode}: {tail}";
                return false;
            }
            byte[] stream = File.ReadAllBytes(streamF);
            framed = new byte[13 + stream.Length];
            framed[0] = (byte)(lc + lp * 9 + pb * 45);
            framed[1] = (byte)(dic & 0xFF); framed[2] = (byte)((dic >> 8) & 0xFF);
            framed[3] = (byte)((dic >> 16) & 0xFF); framed[4] = (byte)((dic >> 24) & 0xFF);
            long u = blob.Length;
            for (int i = 5; i <= 12; i++) { framed[i] = (byte)(u & 0xFF); u >>= 8; } // LE64: LSB at [5]
            Array.Copy(stream, 0, framed, 13, stream.Length);
            if (framed.Length > maxFramed)
            {
                note = $"python stream {stream.Length:N0} B still {framed.Length - maxFramed:N0} B over the cap";
                framed = Array.Empty<byte>();
                return false;
            }
            note = $"python outer {stream.Length:N0} B, margin {maxFramed - framed.Length:N0} B";
            return true;
        }
        catch (Exception ex)
        {
            note = "python failed: " + ex.Message;
            return false;
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* best effort */ }
        }
    }

    static string[]? FindPython()
    {
        if (_probed) return _py;
        _probed = true;
        foreach (string name in new[] { "python", "python3", "py" })
        {
            try
            {
                var psi = new ProcessStartInfo(name, "-c \"import lzma,sys;sys.stdout.write('OK')\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var p = Process.Start(psi);
                if (p == null) { _probeLog += name + ":no-start "; continue; }
                string so = p.StandardOutput.ReadToEnd();
                p.WaitForExit(15_000);
                if (p.ExitCode == 0 && so.Contains("OK")) { _py = new[] { name }; return _py; }
                _probeLog += $"{name}:exit{p.ExitCode} ";
            }
            catch (Exception ex)
            {
                _probeLog += $"{name}:{ex.GetType().Name} ";
            }
        }
        return null;
    }
}