using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace DotNetCoverageMcp.Services;

/// <summary>
/// A lock on a path held across this server's concurrent calls and across other server
/// processes. MCP clients start one server per session, so agents working side by side on one
/// repository usually run separate processes, and an in-memory lock alone kept nothing apart: two
/// processes appending to one test file each read it and wrote it back, and the second write
/// dropped the first one's test while both reported success.
/// <para>
/// Callers in this process queue on a semaphore, so they wait without polling. Across processes
/// the lock is a file opened with FileShare.None (an exclusive flock on Linux and macOS), which the
/// OS releases if the holder dies; the handle is not inherited by child processes such as
/// dotnet test. Lock files are never deleted: on Linux and macOS a caller could then lock a new
/// file at the same path while another still held the old one. They are empty and kept in the
/// user's temp folder, out of the repository.
/// </para>
/// </summary>
internal static class ProcessLock
{
    private static readonly string Folder =
        Path.Combine(Path.GetTempPath(), $"dotnet-coverage-mcp-{Environment.UserName}", "locks");
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> InProcess = new();
    private static readonly TimeSpan MaxPoll = TimeSpan.FromMilliseconds(250);

    /// <summary>The lock file for a path: the same for every process and every spelling of the path.</summary>
    internal static string LockFile(string path)
    {
        var full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) full = full.ToUpperInvariant();
        return Path.Combine(Folder, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full)))[..16] + ".lock");
    }

    /// <summary>
    /// Holds the lock on <paramref name="path"/> until the result is disposed; null when it was
    /// still taken after <paramref name="wait"/>. <paramref name="onWait"/> runs once, when the
    /// caller first has to wait.
    /// </summary>
    public static async Task<IDisposable?> AcquireAsync(
        string path, TimeSpan wait, Action? onWait = null, CancellationToken cancellationToken = default)
    {
        var file = LockFile(path);
        var gate = InProcess.GetOrAdd(file, _ => new SemaphoreSlim(1, 1));
        var clock = Stopwatch.StartNew();
        var waiting = false;
        void Waiting()
        {
            if (waiting) return;
            waiting = true;
            onWait?.Invoke();
        }

        if (!await gate.WaitAsync(0, cancellationToken))
        {
            Waiting();
            if (!await gate.WaitAsync(wait, cancellationToken)) return null;
        }

        try
        {
            var poll = TimeSpan.FromMilliseconds(10);
            while (true)
            {
                try
                {
                    Directory.CreateDirectory(Folder);
                    return new Held(new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None), gate);
                }
                catch (UnauthorizedAccessException)
                {
                    // ponytail: a temp folder this user can't write leaves only the in-process lock.
                    return new Held(null, gate);
                }
                catch (IOException) when (clock.Elapsed < wait)
                {
                    // Another process holds it.
                    Waiting();
                    await Task.Delay(poll, cancellationToken);
                    poll = TimeSpan.FromTicks(Math.Min(poll.Ticks * 2, MaxPoll.Ticks));
                }
            }
        }
        catch (IOException)
        {
            gate.Release();
            return null;
        }
        catch
        {
            gate.Release();
            throw;
        }
    }

    private sealed class Held(FileStream? file, SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            file?.Dispose();
            gate.Release();
        }
    }
}
