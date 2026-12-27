// Shared InitialDirectory logic for file dialogs. Without one the shell may reopen its last location,
// and if that was a search folder it rejects typed paths.
namespace BiosEditor;

static class DialogDir
{
    // Set by MainForm whenever a ROM is loaded; defaults for the dialogs.
    public static string RomDir = "";
    // Full path of the loaded ROM. Save names keep the whole filename, since extensions such as .F4b
    // or .CAP matter.
    public static string RomPath = "";

    public static string Pick(string? dir)
    {
        if (!string.IsNullOrEmpty(dir) && System.IO.Directory.Exists(dir)) return dir;
        string baseDir = AppContext.BaseDirectory;
        return System.IO.Directory.Exists(baseDir) ? baseDir : "";
    }
}