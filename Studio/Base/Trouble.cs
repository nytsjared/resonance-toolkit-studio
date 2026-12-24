using System;
using System.IO;

namespace ResonanceStudio.Base;

/// <summary>What went wrong, in words a user can act on. The exception itself goes to the log.</summary>
public static class Trouble
{
    /// <summary>The cause of a failure as a short sentence, or null when it is none of the common ones.</summary>
    public static string Words(Exception e)
    {
        for (; e != null; e = e.InnerException)
        {
            int code = e.HResult & 0xFFFF;   // the Windows error behind it
            if (e is DirectoryNotFoundException or DriveNotFoundException || e is IOException && code is 3 or 21) return "The folder is not there.";
            if (e is UnauthorizedAccessException) return "Windows does not allow writing in that folder.";
            if (e is IOException && code is 39 or 112) return "The drive is full.";
            if (e is IOException && code is 32 or 33) return "A file is open in another program.";
            if (e is OutOfMemoryException) return "There was not enough memory. Close other programs and try again.";
        }
        return null;
    }

    /// <summary>The cause, or the advice to look into the log.</summary>
    public static string WordsOrLog(Exception e) => Words(e) ?? "The details are in the log.";

    /// <summary>Files could not be written: true when that is because the folder's drive has no room left.</summary>
    public static bool Full(string folder)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))).AvailableFreeSpace < 100L << 20; }
        catch (Exception) { return false; }
    }
}
