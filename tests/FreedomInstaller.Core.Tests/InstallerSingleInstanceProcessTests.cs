using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Xunit;

namespace FreedomInstaller.Core.Tests;

public sealed class InstallerSingleInstanceProcessTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(35);

    [Fact]
    public async Task Concurrent_launches_allow_only_one_owner_and_cancelling_keeps_it_running()
    {
        string name = Guid.NewGuid().ToString("N");
        using var first = new Probe(name);
        using var second = new Probe(name);
        await Task.WhenAll(first.ReadyAsync(), second.ReadyAsync());
        first.Send("enter");
        second.Send("enter");

        string[] results = await Task.WhenAll(first.NextAsync(), second.NextAsync());
        Assert.Contains("Started", results);
        Assert.Contains("Choose", results);
        var owner = results[0] == "Started" ? first : second;
        var challenger = results[0] == "Choose" ? first : second;
        challenger.Send("cancel");
        await challenger.ExpectAsync("Cancelled");
        await challenger.ExitedAsync();
        Assert.False(owner.HasExited);
        owner.Send("exit");
        await owner.ExitedAsync();
    }

    [Fact]
    public async Task Replacement_waits_for_release_and_an_older_prompt_cannot_close_the_successor()
    {
        string name = Guid.NewGuid().ToString("N");
        using var owner = new Probe(name);
        await owner.EnterAsync("Started");
        using var first = new Probe(name);
        using var stale = new Probe(name);
        await first.EnterAsync("Choose");
        await stale.EnterAsync("Choose");

        first.Send("replace");
        await owner.ExpectAsync("CloseRequested");
        Task<string> takeover = first.NextAsync();
        // The original installer agreed but is still open. A fresh launch must still see an owner.
        using (var observer = new Probe(name))
        {
            await observer.EnterAsync("Choose");
            observer.Send("cancel");
            await observer.ExpectAsync("Cancelled");
            await observer.ExitedAsync();
        }
        Assert.False(takeover.IsCompleted);
        owner.Send("exit");
        await owner.ExitedAsync();
        Assert.Equal("Started", await takeover);

        stale.Send("replace");
        await stale.ExpectAsync("Unavailable");
        await stale.ExitedAsync();
        first.Send("exit");
        await first.ExitedAsync();
        // No CloseRequested callback was delivered to the new owner by the stale decision.
        Assert.Null(await first.NextLineAsync());
    }

    [Fact]
    public async Task Busy_owner_refuses_replacement_and_keeps_exclusive_access()
    {
        string name = Guid.NewGuid().ToString("N");
        using var owner = new Probe(name, "busy");
        await owner.EnterAsync("Started");
        using var newcomer = new Probe(name);
        await newcomer.EnterAsync("Choose");
        newcomer.Send("replace");
        await newcomer.ExpectAsync("Busy");
        await owner.ExpectAsync("CloseRequested");
        await newcomer.ExitedAsync();

        using var observer = new Probe(name);
        await observer.EnterAsync("Choose");
        observer.Send("cancel");
        await observer.ExpectAsync("Cancelled");
        await observer.ExitedAsync();
        owner.Send("exit");
        await owner.ExitedAsync();
    }

    [Fact]
    public async Task Busy_owner_answers_concurrent_immediate_replacement_requests()
    {
        string name = Guid.NewGuid().ToString("N");
        using var owner = new Probe(name, "busy");
        await owner.EnterAsync("Started");
        for (int round = 0; round < 8; round++)
        {
            using var first = new Probe(name, "immediate");
            using var second = new Probe(name, "immediate");
            await Task.WhenAll(first.ReadyAsync(), second.ReadyAsync());
            first.Send("enter");
            second.Send("enter");
            await Task.WhenAll(first.ExpectAsync("Busy"), second.ExpectAsync("Busy"));
            await owner.ExpectAsync("CloseRequested");
            await owner.ExpectAsync("CloseRequested");
            await Task.WhenAll(first.ExitedAsync(), second.ExitedAsync());
        }
        owner.Send("exit");
        await owner.ExitedAsync();
    }

    [Fact]
    public async Task Idle_owners_receive_immediate_replacement_requests_across_repeated_starts()
    {
        string name = Guid.NewGuid().ToString("N");
        for (int round = 0; round < 8; round++)
        {
            using var owner = new Probe(name);
            await owner.EnterAsync("Started");
            using var next = new Probe(name, "immediate");
            await next.ReadyAsync();
            next.Send("enter");
            Task<string> closeRequest = owner.NextAsync();
            Task<string> result = next.NextAsync();
            if (await Task.WhenAny(closeRequest, result) == result)
                Assert.Fail($"Round {round + 1}: replacement returned {await result} before the owner received its close request.");
            Assert.Equal("CloseRequested", await closeRequest);
            owner.Send("exit");
            await owner.ExitedAsync();
            Assert.Equal("Started", await result);
            next.Send("exit");
            await next.ExitedAsync();
        }
    }

    [Fact]
    public async Task Killing_the_owner_releases_its_lock_for_a_new_launch()
    {
        string name = Guid.NewGuid().ToString("N");
        using var owner = new Probe(name);
        await owner.EnterAsync("Started");
        await owner.CrashAsync();

        using var next = new Probe(name);
        await next.EnterAsync("Started");
        next.Send("exit");
        await next.ExitedAsync();
    }

    [Fact]
    public async Task Planned_restart_waits_for_owner_without_requesting_a_close()
    {
        string name = Guid.NewGuid().ToString("N");
        using var owner = new Probe(name);
        await owner.EnterAsync("Started");
        using var relaunch = new Probe(name, "handoff");
        await relaunch.EnterAsync("Waiting");
        Task<string> takeover = relaunch.NextAsync();
        using (var observer = new Probe(name))
        {
            await observer.EnterAsync("Choose");
            observer.Send("cancel");
            await observer.ExpectAsync("Cancelled");
            await observer.ExitedAsync();
        }
        Assert.False(takeover.IsCompleted);
        owner.Send("exit");
        await owner.ExitedAsync();
        Assert.Null(await owner.NextLineAsync());
        Assert.Equal("Started", await takeover);
        relaunch.Send("exit");
        await relaunch.ExitedAsync();
    }

    [Fact]
    public async Task Expired_replacement_cannot_close_the_owner_when_its_ui_resumes()
    {
        string name = Guid.NewGuid().ToString("N");
        using var owner = new Probe(name, "delayed-close");
        await owner.EnterAsync("Started");
        using var newcomer = new Probe(name, "short-timeout");
        await newcomer.EnterAsync("Choose");

        newcomer.Send("replace");
        await owner.ExpectAsync("CloseRequested");
        await newcomer.ExpectAsync("Unavailable");
        await newcomer.ExitedAsync();

        owner.Send("dispatch");
        await owner.ExpectAsync("CloseSuppressed");
        using var observer = new Probe(name);
        await observer.EnterAsync("Choose");
        observer.Send("cancel");
        await observer.ExpectAsync("Cancelled");
        await observer.ExitedAsync();

        owner.Send("exit");
        await owner.ExitedAsync();
    }

    private sealed class Probe : IDisposable
    {
        private readonly Process _process;

        public Probe(string name, string mode = "idle")
        {
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true
            };
            start.ArgumentList.Add(typeof(Probe).Assembly.Location);
            start.ArgumentList.Add("--instance-probe");
            start.ArgumentList.Add(name);
            start.ArgumentList.Add(mode);
            _process = Process.Start(start) ?? throw new InvalidOperationException("Could not launch the instance probe.");
        }

        public bool HasExited => _process.HasExited;
        public Task ReadyAsync() => ExpectAsync("Ready");
        public void Send(string command)
        {
            _process.StandardInput.WriteLine(command);
            _process.StandardInput.Flush();
        }
        public Task<string?> NextLineAsync() => _process.StandardOutput.ReadLineAsync().WaitAsync(Deadline);
        public async Task<string> NextAsync() => await NextLineAsync() ?? throw new InvalidOperationException("Probe closed its output unexpectedly.");
        public async Task ExpectAsync(string expected) => Assert.Equal(expected, await NextAsync());

        public async Task EnterAsync(string expected)
        {
            await ReadyAsync();
            Send("enter");
            await ExpectAsync(expected);
        }

        public async Task ExitedAsync()
        {
            await _process.WaitForExitAsync().WaitAsync(Deadline);
            Assert.Equal(0, _process.ExitCode);
        }

        public async Task CrashAsync()
        {
            _process.Kill();
            await _process.WaitForExitAsync().WaitAsync(Deadline);
        }

        public void Dispose()
        {
            try
            {
                if (_process.HasExited) return;
                try { _process.Kill(); }
                catch (InvalidOperationException) when (_process.HasExited) { }
                if (!_process.WaitForExit((int)Deadline.TotalMilliseconds))
                    throw new TimeoutException("A test probe did not exit after termination.");
            }
            finally
            {
                _process.Dispose();
            }
        }
    }
}
