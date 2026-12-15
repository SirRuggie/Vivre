using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Vivre.Core.IO;

/// <summary>
/// Copies a large file without routing it through the Windows file cache (CopyFileEx with
/// COPY_FILE_NO_BUFFERING, the same mechanism as <c>robocopy /J</c>).
/// </summary>
/// <remarks>
/// A buffered copy of a multi-GB CU package dirties that much system cache. Two such copies in
/// parallel made the whole controller (APVHOP, 2026-12-15) unresponsive for 30–60 s at the start of
/// every Server 2016 run. Metadata and overwrite semantics match <see cref="File.Copy(string, string, bool)"/>,
/// which also calls CopyFileEx. Cancellation is observed between chunks. Off Windows (tests) it falls
/// back to <see cref="File.Copy(string, string, bool)"/>.
/// </remarks>
internal static class UnbufferedFileCopy
{
    private const uint CopyFileNoBuffering = 0x00001000;
    private const uint ProgressContinue = 0;
    private const uint ProgressCancel = 1;
    private const int ErrorRequestAborted = 1235;

    private delegate uint CopyProgressRoutine(
        long totalFileSize, long totalBytesTransferred, long streamSize, long streamBytesTransferred,
        uint streamNumber, uint callbackReason, IntPtr sourceFile, IntPtr destinationFile, IntPtr data);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CopyFileExW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CopyFileEx(
        string existingFileName, string newFileName, CopyProgressRoutine? progressRoutine,
        IntPtr data, IntPtr cancel, uint copyFlags);

    public static void Copy(string source, string destination, CancellationToken token = default,
        Action<long, long>? onProgress = null)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
        {
            File.Copy(source, destination, overwrite: true);
            long length = new FileInfo(destination).Length;
            onProgress?.Invoke(length, length);
            return;
        }

        CopyProgressRoutine progress = (totalSize, transferred, _, _, _, _, _, _, _) =>
        {
            if (token.IsCancellationRequested) return ProgressCancel;
            try { onProgress?.Invoke(transferred, totalSize); }
            catch (Exception) { /* a progress consumer must never abort the copy */ }
            return ProgressContinue;
        };

        bool ok = CopyFileEx(source, destination, progress, IntPtr.Zero, IntPtr.Zero, CopyFileNoBuffering);
        int error = ok ? 0 : Marshal.GetLastWin32Error();
        GC.KeepAlive(progress);

        if (ok) return;
        if (error == ErrorRequestAborted) token.ThrowIfCancellationRequested();
        throw new IOException(
            $"Copying '{Path.GetFileName(source)}' to '{destination}' failed: {new Win32Exception(error).Message}",
            new Win32Exception(error));
    }
}
