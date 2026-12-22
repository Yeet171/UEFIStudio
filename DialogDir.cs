// DialogDir.cs — shared InitialDirectory logic for every file dialog.
//
// The shell common dialogs restore the user's "last used location" MRU when they
// open with no InitialDirectory. If that MRU happens to be a *search* folder
// (e.g. "Search Results in Z:\..."), a typed filename is interpreted as a search
// term scoped to that folder instead of a path: the file list shows "No items
// match your search" and the dialog rejects the path with "The file name is not
// valid." — even for a perfectly good absolute path. Always handing the dialog a
// real existing directory as InitialDirectory keeps it out of search mode.
namespace BiosEditor;

static class DialogDir
{
    // Set by MainForm whenever a ROM is loaded; defaults for the dialogs.
    public static string RomDir = "";
    // Full path of the loaded ROM — the save dialog derives its default name from
    // it (full input filename + ".edited.ROM"): version-suffixed extensions
    // (.F4b, .170, .CAP) are meaningful on Gigabyte/MSI/ASUS and must survive.
    public static string RomPath = "";

    public static string Pick(string? dir)
    {
        if (!string.IsNullOrEmpty(dir) && System.IO.Directory.Exists(dir)) return dir;
        string baseDir = AppContext.BaseDirectory;
        return System.IO.Directory.Exists(baseDir) ? baseDir : "";
    }
}