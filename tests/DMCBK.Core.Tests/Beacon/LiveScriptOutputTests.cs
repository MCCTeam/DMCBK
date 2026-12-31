using DMCBK.Core.Beacon;
using DMCBK.Core.Commands;
using DMCBK.Core.Tests.Fakes;
using DMCBK.Testing.Server;
using Microsoft.Extensions.Logging.Abstractions;
using Umpk.Auth;
using Umpk.Protocol.Java;
using Umpk.Protocol.Java.Packets;
using Umpk.Text;
using Xunit;

namespace DMCBK.Core.Tests.Beacon;

/// <summary>
/// <c>show</c> and failures from work that no caller waits for: event handlers, timers, tasks and plugin calls.
/// Their run results have no reader in a live client, so the host's command output is the only place a user can see them.
/// </summary>
public sealed class LiveScriptOutputTests
{
    [Fact]
    public async Task ChatHandler_ShowReachesTheHostOnce()
    {
        await using LiveSession session = await LiveSession.StartAsync();
        await session.RunAsync("on server_message when text contains \"ping\"\n  show \"heard {text}\"\nend on\n");
        await session.SendAsync(new ClientboundSystemChatPacket(Component.Text("ping one"), false));
        await session.WaitForLineAsync("heard ping one");
        await session.SendAsync(new ClientboundSystemChatPacket(Component.Text("ping two"), false));
        await session.WaitForLineAsync("heard ping two");

        Assert.Equal(["heard ping one", "heard ping two"], session.Lines);
    }

    [Fact]
    public async Task ContainerHandlers_ShowAndFailuresReachTheHost()
    {
        await using LiveSession session = await LiveSession.StartAsync();
        await session.RunAsync("on container_open\n  show \"opened {title}\"\n  set x to 1 / 0\nend on\non container_close\n  show \"closed {window}\"\nend on\n");
        await session.SendAsync(new ClientboundOpenScreenPacket(3, 0, Component.Text("Shop"), null, 0, null));
        await session.WaitForLineAsync("opened Shop");
        await session.WaitForLineAsync("container_open");
        await session.SendAsync(new ClientboundContainerClosePacket(3));
        await session.WaitForLineAsync("closed 3");
    }

    [Fact]
    public async Task Timers_ShowAndFailuresReachTheHost()
    {
        await using LiveSession session = await LiveSession.StartAsync();
        await session.RunAsync("in 1 seconds do\n  show \"once\"\nend in\nevery 1 seconds\n  show \"tick\"\n  set x to 1 / 0\nend every\n");
        await session.WaitForLineAsync("once");
        await session.WaitForLineAsync("tick");
        await session.WaitForLineAsync("every");

        Assert.Single(session.Lines, line => line == "once");
    }

    /// <summary>A line before a long wait must not be held back, or lost when the session ends during the wait.</summary>
    [Fact]
    public async Task ShowBeforeAWait_ArrivesWhileTheHandlerStillWaits()
    {
        await using LiveSession session = await LiveSession.StartAsync();
        await session.RunAsync("on container_open\n  show \"before\"\n  wait 10 minutes\n  show \"after\"\nend on\n");
        await session.SendAsync(new ClientboundOpenScreenPacket(3, 0, Component.Text("Shop"), null, 0, null));
        await session.WaitForLineAsync("before");

        Assert.DoesNotContain("after", session.Lines);
    }

    [Fact]
    public async Task TaskStartedByAHandler_ShowReachesTheHostOnce()
    {
        await using LiveSession session = await LiveSession.StartAsync();
        await session.RunAsync("function work()\n  wait 1 second\n  show \"from task\"\nend function\non container_open\n  start work()\n  set active to tasks()\n  await active[0].id\n  show \"joined\"\nend on\n");
        await session.SendAsync(new ClientboundOpenScreenPacket(3, 0, Component.Text("Shop"), null, 0, null));
        await session.WaitForLineAsync("joined");

        Assert.Equal(["from task", "joined"], session.Lines);
    }

    [Fact]
    public async Task ExportCalledByAPlugin_ShowReachesTheHost()
    {
        await using LiveSession session = await LiveSession.StartAsync();
        await session.RunAsync("export function greet(name)\n  show \"hello {name}\"\n  return 1\nend function\n");

        await session.Client.Scripts.Runtime.Engine.CallExportFromHostAsync("probe", "greet", ["Alex"], session.Token);

        Assert.Equal(["hello Alex"], session.Lines);
    }

    /// <summary>The caller of a run already renders its result, so these lines must not also go to the host.</summary>
    [Fact]
    public async Task TopLevelAndStartHook_ShowStaysInTheRunResult()
    {
        await using LiveSession session = await LiveSession.StartAsync();
        BeaconRunResult run = await session.RunAsync("show \"top\"\non start\n  show \"started\"\nend on\n");

        Assert.Equal(["top", "started"], run.LocalOutput);
        Assert.Empty(session.Lines);
    }

    /// <summary>A joined task belongs to the run result. A task that outlives the run has no other reader than the host.</summary>
    [Fact]
    public async Task TasksStartedByARun_JoinedLinesStayInTheResultAndLaterLinesReachTheHost()
    {
        await using LiveSession session = await LiveSession.StartAsync();
        BeaconRunResult run = await session.RunAsync("function work(name)\n  show \"{name} first\"\n  wait 1 second\n  show \"{name} second\"\nend function\nstart work(\"joined\")\nset active to tasks()\nawait active[0].id\nstart work(\"loose\")\n");
        await session.WaitForLineAsync("loose second");

        Assert.Equal(["joined first", "joined second"], run.LocalOutput);
        Assert.Equal(["loose first", "loose second"], session.Lines);
    }

    private sealed class LiveSession : IAsyncDisposable, IHostInterface, ICommandOutput
    {
        private readonly CancellationTokenSource _deadline = new(McPluginSessionHarness.Budget);
        private readonly FakeJavaServer _server = FakeJavaServer.Create();
        private readonly string _root = Directory.CreateTempSubdirectory("dmcbk-show-").FullName;
        private readonly List<string> _lines = [];

        private LiveSession()
            => Client = McPluginSessionHarness.BuildClient(_server, "Tester", _root, NullLoggerFactory.Instance, hostInterface: this);

        public Client Client { get; }

        public CancellationToken Token => _deadline.Token;

        public IUserPrompt? Prompt => null;

        public IAuthInteraction? AuthInteraction => null;

        public ICommandOutput CommandOutput => this;

        public string[] Lines
        {
            get
            {
                lock (_lines)
                    return [.. _lines];
            }
        }

        public static async Task<LiveSession> StartAsync()
        {
            var session = new LiveSession();
            Task starting = session.Client.StartAsync(session.Token);
            await McPluginSessionHarness.DriveLoginAsync(session._server, session.Token);
            await starting.WaitAsync(session.Token);
            return session;
        }

        public void WriteLine(string text)
        {
            lock (_lines)
                _lines.Add(text);
        }

        public async Task<BeaconRunResult> RunAsync(string body)
        {
            BeaconRunResult run = await Client.Scripts.RunAsync("probe", "# beacon 1\n" + body);
            Assert.True(run.Success, run.Error?.Message ?? "run failed");
            return run;
        }

        public Task SendAsync<TPacket>(TPacket packet)
            where TPacket : class, IPacket
            => McPluginSessionHarness.SendAsync(_server, ProtocolPhase.Play, packet, Token);

        public async Task WaitForLineAsync(string needle)
        {
            while (!Lines.Any(line => line.Contains(needle, StringComparison.Ordinal)))
            {
                Assert.False(Token.IsCancellationRequested, $"The host never received '{needle}'. It received: [{string.Join(" | ", Lines)}]");
                await Task.Delay(10);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await _server.DisposeAsync();
            _deadline.Dispose();
            Directory.Delete(_root, recursive: true);
        }
    }
}
