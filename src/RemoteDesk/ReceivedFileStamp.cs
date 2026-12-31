using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RemoteDesk;

// Keep the identity of the locally saved file with its task. Paths alone can
// refer to another file after a rename or replacement in Downloads.
internal sealed record ReceivedFileStamp(string Path, uint Volume, ulong Index, ulong Length, ulong LastWrite)
{
    internal static IReadOnlyList<ReceivedFileStamp> Capture(IReadOnlyList<string>? files)
    {
        if (files is not { Count: > 0 }) return [];
        var batch = new ReceivedFileStamp[files.Count];
        for (int i = 0; i < batch.Length; i++)
        {
            if (Read(files[i]) is not { } stamp) return [];
            batch[i] = stamp;
        }
        return Array.AsReadOnly(batch);
    }

    internal bool Unchanged() => this == Read(Path);

    internal static ReceivedFileStamp? Read(string path)
    {
        if (!System.IO.Path.IsPathFullyQualified(path) || path.Contains('\0')) return null;
        const uint readAttributes = 0x80, openExisting = 3, openReparsePoint = 0x00200000;
        using var handle = CreateFileW(path, readAttributes, FileShare.ReadWrite | FileShare.Delete,
            0, openExisting, openReparsePoint, 0);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) || info.Links != 1 ||
            (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return null;
        return new(path, info.Volume, Join(info.IndexHigh, info.IndexLow), Join(info.LengthHigh, info.LengthLow),
            Join(info.WriteHigh, info.WriteLow));
    }

    private static ulong Join(uint high, uint low) => ((ulong)high << 32) | low;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public FileAttributes Attributes;
        public uint CreatedLow, CreatedHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint Volume, LengthHigh, LengthLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);
}
