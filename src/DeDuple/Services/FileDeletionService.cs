using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace DeDuple.Services;

public sealed record DeleteResult(int DeletedCount, long FreedBytes, List<(string Path, string Error)> Failures);

public static class FileDeletionService
{
    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
    private struct SHFILEOPSTRUCT32
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpszProgressTitle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT64
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW32(ref SHFILEOPSTRUCT32 fileOp);

    [DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW64(ref SHFILEOPSTRUCT64 fileOp);

    public static void MoveToRecycleBin(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (!File.Exists(path))
        {
            throw new FileNotFoundException("File not found.", path);
        }

        const ushort flags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT;
        var doubleNullPath = path + "\0\0";

        int result;
        bool aborted;

        if (IntPtr.Size == 4)
        {
            var fileOp = new SHFILEOPSTRUCT32
            {
                wFunc = FO_DELETE,
                pFrom = doubleNullPath,
                fFlags = flags
            };
            result = SHFileOperationW32(ref fileOp);
            aborted = fileOp.fAnyOperationsAborted;
        }
        else
        {
            var fileOp = new SHFILEOPSTRUCT64
            {
                wFunc = FO_DELETE,
                pFrom = doubleNullPath,
                fFlags = flags
            };
            result = SHFileOperationW64(ref fileOp);
            aborted = fileOp.fAnyOperationsAborted;
        }

        if (result != 0)
        {
            throw new IOException($"Failed to move file to Recycle Bin (error code 0x{result:X}).");
        }

        if (aborted)
        {
            throw new OperationCanceledException("Moving file to Recycle Bin was aborted.");
        }
    }

    public static void DeletePermanently(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        File.Delete(path);
    }

    public static void OpenFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return;
        }

        Process.Start(new ProcessStartInfo(path)
        {
            UseShellExecute = true
        });
    }

    public static void RevealInExplorer(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (File.Exists(path))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
            {
                UseShellExecute = true
            });
        }
        else
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{directory}\"")
                {
                    UseShellExecute = true
                });
            }
        }
    }
}
