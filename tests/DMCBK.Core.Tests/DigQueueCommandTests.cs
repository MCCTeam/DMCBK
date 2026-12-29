using DMCBK.Core.Commands;
using DMCBK.Core.Tests.Fakes;
using Umpk.Geometry;
using Umpk.Protocol.Java;
using Umpk.Protocol.Java.Packets;
using Xunit;
using Fixture = DMCBK.Core.Tests.BlockInteractionCommandTests.Fixture;

namespace DMCBK.Core.Tests;

public sealed class DigQueueCommandTests
{
    private static readonly BlockPos Second = new(3, 64, 1);
    private static readonly Vec3d Feet = new(2.5, 64, 3.5);

    [Fact]
    public async Task CoordinateDigsSentTogetherRunInOrder()
    {
        using var budget = new CancellationTokenSource(McPluginSessionHarness.Budget);
        CancellationToken ct = budget.Token;
        await using Fixture fixture = await Fixture.CreateAsync(Feet, ct, survival: true, block: "obsidian");
        await fixture.SetBlockAsync(Second, "obsidian", ct);

        Assert.Equal(CmdStatus.Done, (await fixture.Client.Commands.DispatchAsync("dig 2 64 1", ct)).Status);
        CmdResult queued = await fixture.Client.Commands.DispatchAsync("dig 3 64 1", ct);
        Assert.Equal(CmdStatus.Done, queued.Status);
        Assert.Equal(CommandStrings.DigQueued("3 64 1", "/"), queued.Message);
        Assert.Equal(CommandStrings.DigAlreadyRunning("/"), (await fixture.Client.Commands.DispatchAsync("dig 3 64 1", ct)).Message);

        ServerboundPlayerActionPacket first = await fixture.NextPacketAsync<ServerboundPlayerActionPacket>(ct);
        Assert.Equal((0, Fixture.Target), (first.Action, first.Position));
        await McPluginSessionHarness.SendAsync(fixture.Server, ProtocolPhase.Play, new ClientboundBlockUpdatePacket(Fixture.Target, 0), ct);
        ServerboundPlayerActionPacket next;
        do
            next = await fixture.NextPacketAsync<ServerboundPlayerActionPacket>(ct);
        while (next.Position == Fixture.Target);
        Assert.Equal((0, Second), (next.Action, next.Position));
        await fixture.Client.Commands.DispatchAsync("dig stop", ct);
    }

    [Fact]
    public async Task StopReleasesTheRunningDigAndClearsTheQueue()
    {
        using var budget = new CancellationTokenSource(McPluginSessionHarness.Budget);
        CancellationToken ct = budget.Token;
        await using Fixture fixture = await Fixture.CreateAsync(Feet, ct, survival: true, block: "obsidian");
        await fixture.SetBlockAsync(Second, "obsidian", ct);
        await fixture.Client.Commands.DispatchAsync("dig 2 64 1", ct);
        await fixture.Client.Commands.DispatchAsync("dig 3 64 1", ct);
        Assert.Equal(0, (await fixture.NextPacketAsync<ServerboundPlayerActionPacket>(ct)).Action);

        Assert.Equal(CmdStatus.Done, (await fixture.Client.Commands.DispatchAsync("dig stop", ct)).Status);
        ServerboundPlayerActionPacket abort = await fixture.NextPacketAsync<ServerboundPlayerActionPacket>(ct);
        Assert.Equal((1, Fixture.Target), (abort.Action, abort.Position));
        Assert.Equal(CommandStrings.DigNotRunning, (await fixture.Client.Commands.DispatchAsync("dig stop", ct)).Message);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
            quiet.CancelAfter(300);
            await fixture.NextPacketAsync<ServerboundPlayerActionPacket>(quiet.Token);
        });
    }

    [Fact]
    public async Task AnUnbreakableBlockIsReportedAndDoesNotBlockTheQueue()
    {
        using var budget = new CancellationTokenSource(McPluginSessionHarness.Budget);
        CancellationToken ct = budget.Token;
        await using Fixture fixture = await Fixture.CreateAsync(Feet, ct, survival: true, block: "bedrock");
        Assert.Equal(CmdStatus.Done, (await fixture.Client.Commands.DispatchAsync("dig 2 64 1", ct)).Status);
        await fixture.Host.WaitForAsync(CommandStrings.DigNotBroken("2 64 1"), ct);
        while ((await fixture.Client.Commands.DispatchAsync("dig stop", ct)).Message != CommandStrings.DigNotRunning)
            await Task.Delay(10, ct);
    }

    [Theory]
    [InlineData("stone_button", "dig 2 64 1")]
    [InlineData("stone_button", "useblock 2 64 1")]
    [InlineData("stone_button", "useitem 2 64 1")]
    [InlineData("white_carpet", "dig 2 64 1")]
    [InlineData("ladder", "useitem 2 64 1")]
    public async Task CoordinateCommandsAimAtTheOutlineOfAThinBlock(string block, string command)
    {
        using var budget = new CancellationTokenSource(McPluginSessionHarness.Budget);
        CancellationToken ct = budget.Token;
        await using Fixture fixture = await Fixture.CreateAsync(Feet, ct, survival: true);
        await fixture.SetBlockAsync(Fixture.Target, block, ct);

        Task<CmdResult> dispatch = Task.Run(() => fixture.Client.Commands.DispatchAsync(command, ct), ct);
        if (command.StartsWith("dig", StringComparison.Ordinal))
            Assert.Equal(Fixture.Target, (await fixture.NextPacketAsync<ServerboundPlayerActionPacket>(ct)).Position);
        else
        {
            ServerboundUseItemOnPacket use = await fixture.NextPacketAsync<ServerboundUseItemOnPacket>(ct);
            Assert.Equal(Fixture.Target, use.Position);
            await fixture.AcknowledgeAsync(use.Sequence, ct);
        }
        Assert.Equal(CmdStatus.Done, (await dispatch).Status);
        await fixture.Client.Commands.DispatchAsync("dig stop", ct);
    }

    [Theory]
    [InlineData("dig 2 64 0")]
    [InlineData("useitem 2 64 0")]
    public async Task ABlockBehindAnotherOneIsReportedAsUnreachable(string command)
    {
        using var budget = new CancellationTokenSource(McPluginSessionHarness.Budget);
        CancellationToken ct = budget.Token;
        // Standing low keeps every face of the rear block hidden.
        await using Fixture fixture = await Fixture.CreateAsync(new Vec3d(2.5, 63, 3.5), ct, survival: true);
        await fixture.SetBlockAsync(new BlockPos(2, 64, 0), "stone", ct);
        CmdResult result = await fixture.Client.Commands.DispatchAsync(command, ct);
        Assert.Equal(CmdStatus.Fail, result.Status);
        Assert.Equal(CommandStrings.BlockUnreachable("2 64 0"), result.Message);
    }
}
