using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DeskCal;

/// <summary>
/// Notices that this program was started from inside a packaged (MSIX) application, such as an AI desktop client, where Windows
/// quietly swaps files under %AppData% for that package's private copies. Such a copy can be weeks old while the rest of the data
/// folder is the real one, and a sync run on that mix deletes records everywhere (2026-12-05). The programs refuse to open such a file.
/// Compiled into DeskCal.App and deskcal-mcp (Windows programs; the shared libraries stay free of Windows calls).
/// </summary>
internal static class DataFolderRedirect
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);

    /// <summary>The file really opened for <paramref name="path"/> when it is a package's private copy; otherwise null.</summary>
    public static string? Find(string path)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(path)) return null;
        try
        {
            string full = Path.GetFullPath(path);
            using var file = File.Open(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new StringBuilder(32768);
            uint n = GetFinalPathNameByHandle(file.SafeFileHandle, buffer, (uint)buffer.Capacity, 0);
            if (n == 0 || n >= buffer.Capacity) return null;
            string actual = buffer.ToString();
            if (actual.StartsWith(@"\\?\", StringComparison.Ordinal)) actual = actual[4..];
            return IsPackageCopy(full, actual) ? actual : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }       // opening the database reports it better
    }

    /// <summary>True when a file asked for outside the packages folder turned out to live in some package's private cache.</summary>
    public static bool IsPackageCopy(string requested, string actual) =>
        !InPackages(requested) && InPackages(actual) && actual.Contains(@"\LocalCache\", StringComparison.OrdinalIgnoreCase);

    private static bool InPackages(string path) => path.Contains(@"\AppData\Local\Packages\", StringComparison.OrdinalIgnoreCase);

    public static string Message(string requested, string actual) =>
        "다른 프로그램(패키지 앱) 안에서 실행되어, 평소의 데이터가 아닌 그 프로그램의 별도 사본이 열립니다.\n" +
        "데이터가 지워지는 것을 막기 위해 실행하지 않습니다. 시작 메뉴나 바탕화면 바로 가기로 M-DeskCal 을 실행하세요.\n\n" +
        $"요청한 파일: {requested}\n실제로 열리는 파일: {actual}";
}
