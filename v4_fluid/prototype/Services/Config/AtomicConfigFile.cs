using System;
using System.IO;
using System.Text;

namespace CCMonitor.V4.Prototype.Services.Config;

/// <summary>
/// One write path for the small JSON files that live under
/// %APPDATA%\CCMonitor. Write a unique sibling file, then replace the target
/// only once the entire new file has been written.
/// </summary>
public static class AtomicConfigFile
{
    public static void WriteAllText(string path, string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var tmp = path + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(tmp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static bool TryWriteAllText(string path, string text, out string error)
    {
        try
        {
            WriteAllText(path, text);
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static string ReadAllText(string path, string fallback = "")
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : fallback;
        }
        catch
        {
            return fallback;
        }
    }
}
