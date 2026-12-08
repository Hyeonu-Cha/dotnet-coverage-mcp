using DotNetCoverageMcp.Services;
using FluentAssertions;

namespace DotNetCoverageMcp.Tests.Unit;

/// <summary>
/// The lock that keeps test-file inserts and runs of one test project apart, across server
/// processes. Another process is played by opening the lock file the way ProcessLock does: that
/// handle bypasses this process's semaphore, exactly as a second server's would.
/// </summary>
public class ProcessLockTests
{
    // A path no other test locks; it need not exist.
    private static string NewPath() => Path.Combine(Path.GetTempPath(), $"pl-{Guid.NewGuid():N}", "Tests.cs");

    private static FileStream HoldAsAnotherProcess(string path)
    {
        var file = ProcessLock.LockFile(path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task HeldByAnotherProcess_WaitsThenGivesUp()
    {
        var path = NewPath();
        var waits = 0;
        using (HoldAsAnotherProcess(path))
        {
            (await ProcessLock.AcquireAsync(path, TimeSpan.FromMilliseconds(300), () => waits++)).Should().BeNull();
        }
        waits.Should().Be(1, "the caller is told once that it waits");

        using var held = await ProcessLock.AcquireAsync(path, TimeSpan.FromSeconds(5));
        held.Should().NotBeNull("the timed-out attempt left nothing held behind");
    }

    [Fact]
    public async Task AnotherProcessLettingGo_LetsTheWaiterIn()
    {
        var path = NewPath();
        var other = HoldAsAnotherProcess(path);
        var waited = false;

        var acquiring = ProcessLock.AcquireAsync(path, TimeSpan.FromSeconds(10), () => waited = true);
        await Task.Delay(200);
        acquiring.IsCompleted.Should().BeFalse();
        other.Dispose();

        using var held = await acquiring;
        held.Should().NotBeNull();
        waited.Should().BeTrue();
    }

    [Fact]
    public async Task CallersInThisProcess_TakeTurns_AndTheLockFileStays()
    {
        var path = NewPath();
        var first = await ProcessLock.AcquireAsync(path, TimeSpan.FromSeconds(5));
        var second = ProcessLock.AcquireAsync(path, TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        second.IsCompleted.Should().BeFalse();

        first!.Dispose();
        first.Dispose(); // twice is harmless
        (await second)!.Dispose();

        // Deleted, a new caller could lock a new file at the same path on Linux and macOS while
        // another still held the old one.
        File.Exists(ProcessLock.LockFile(path)).Should().BeTrue();
    }

    [Fact]
    public async Task HeldInThisProcess_PastTheWait_GivesUp()
    {
        var path = NewPath();
        using var first = await ProcessLock.AcquireAsync(path, TimeSpan.FromSeconds(1));

        (await ProcessLock.AcquireAsync(path, TimeSpan.FromMilliseconds(100))).Should().BeNull();
    }

    [Fact]
    public async Task LockFileThatCannotBeOpened_LeavesTheInProcessLock()
    {
        // A temp folder this user can't write to: calls in this process still take turns.
        var path = NewPath();
        var lockFile = ProcessLock.LockFile(path);
        Directory.CreateDirectory(lockFile); // a folder where the lock file goes can't be opened as one
        try
        {
            var first = await ProcessLock.AcquireAsync(path, TimeSpan.FromSeconds(1));
            first.Should().NotBeNull();
            (await ProcessLock.AcquireAsync(path, TimeSpan.FromMilliseconds(100))).Should().BeNull();
            first!.Dispose();
            using var again = await ProcessLock.AcquireAsync(path, TimeSpan.FromSeconds(1));
            again.Should().NotBeNull();
        }
        finally
        {
            Directory.Delete(lockFile);
        }
    }

    [Fact]
    public async Task DifferentPaths_DoNotWaitForEachOther()
    {
        using var a = await ProcessLock.AcquireAsync(NewPath(), TimeSpan.FromSeconds(1));
        using var b = await ProcessLock.AcquireAsync(NewPath(), TimeSpan.FromSeconds(1));

        a.Should().NotBeNull();
        b.Should().NotBeNull();
    }

    [Fact]
    public async Task Cancelled_WhileWaiting_Throws_AndHoldsNothing()
    {
        var path = NewPath();
        using var cts = new CancellationTokenSource(200);
        using (HoldAsAnotherProcess(path))
        {
            var act = () => ProcessLock.AcquireAsync(path, TimeSpan.FromSeconds(10), cancellationToken: cts.Token);
            await act.Should().ThrowAsync<OperationCanceledException>();
        }

        using var held = await ProcessLock.AcquireAsync(path, TimeSpan.FromSeconds(1));
        held.Should().NotBeNull();
    }

    [Fact]
    public void LockFile_IsTheSameForEverySpellingOfAPath()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pl-spelling");

        ProcessLock.LockFile(Path.Combine(dir, ".", "sub", "..", "Tests.cs"))
            .Should().Be(ProcessLock.LockFile(Path.Combine(dir, "Tests.cs")));
        ProcessLock.LockFile(Path.Combine(dir, "Other.cs")).Should().NotBe(ProcessLock.LockFile(Path.Combine(dir, "Tests.cs")));
    }
}
