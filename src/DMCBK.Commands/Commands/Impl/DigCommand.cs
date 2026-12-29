using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using DMCBK.Core.Commands.ArgumentTypes;
using DMCBK.Core.Localization;
using Umpk.Client.Actions;
using Umpk.Client.Snapshots;
using Umpk.Commands;
using Umpk.Game.Players;
using Umpk.Geometry;

namespace DMCBK.Core.Commands.Impl;

/// <summary>Starts a held block attack without blocking command input. Coordinate digs sent while one is running wait their turn. The registering client owns completion, cancellation and disposal.</summary>
public sealed class DigCommand : CommandBase, IAsyncDisposable
{
    private const int MaxQueued = 256;

    private readonly object _gate = new();
    private readonly Queue<Attack> _queue = new();
    private Attack? _attack;
    private Task _worker = Task.CompletedTask;
    private Task? _disposeTask;
    private bool _disposed;

    private sealed class Attack(CommandContext ctx, BlockPos position)
    {
        public CommandContext Context { get; } = ctx;
        public BlockPos Position { get; } = position;
        public CancellationTokenSource Cancellation { get; } = CancellationTokenSource.CreateLinkedTokenSource(ctx.Cancellation);
    }

    /// <summary>Creates a block-attack command. The registering host owns its disposal.</summary>
    public DigCommand() { }


    /// <inheritdoc/>
    public override string CmdName => "dig";

    /// <inheritdoc/>
    public override string CmdDesc => McStrings.Get("cmd.dig.desc");

    /// <inheritdoc/>
    public override string CmdUsage => "dig [<x> <y> <z>|stop]";

    /// <inheritdoc/>
    public override CommandCategory Category => CommandCategory.World;

    /// <inheritdoc/>
    public override IReadOnlyList<UsageLine> UsageLines =>
    [
        new(string.Empty, "break the block you are looking at"),
        new("<x> <y> <z>", "break a specific block"),
        new("stop", CommandStrings.DigStopHelp),
    ];

    /// <inheritdoc/>
    public override CommandFeature RequiredFeatures => CommandFeature.Terrain;

    /// <inheritdoc/>
    public override IReadOnlyList<string> Examples => ["dig", "dig 150 79 380", "dig stop"];

    /// <inheritdoc/>
    public override IReadOnlyList<string> SeeAlso => ["useblock", "blockinfo"];

    /// <inheritdoc/>
    public override string? ManTopic => "movement";

    /// <inheritdoc/>
    public override void Register(CommandBuilder<CommandContext> builder)
    {
        CommandNodeBuilder<CommandContext> help = RegisterHelp(builder, CmdName, ShowUsage);
        builder.Literal(CmdName, l => l
            .Executes(ctx => DigLookAt(ctx.Source))
            .ThenLiteral("stop", h => h.Executes(ctx => Stop(ctx.Source)))
            .ThenArgument("Location", DmcbkArguments.Location(), h => h
                .Executes(ctx => DigAt(ctx.Source, ctx.GetArgument<CommandLocation>("Location"))))
            .ThenLiteral("_help", h => h.Executes(ctx => ShowUsage(ctx.Source)).RedirectTo(help)));
    }

    private int DigLookAt(CommandContext ctx)
    {
        if (!ctx.TerrainEnabled)
            return ctx.Result.Set(CmdStatus.FailNeedTerrain);

        if (!ctx.InSession)
            return ctx.Result.Fail(WorldCommandText.NotConnected(ctx));
        if (RejectBusy(ctx) is int refused)
            return refused;

        BlockRaycastHit? hit = ctx.Run(ct => ctx.Game.World.RaycastAsync(4.5, false, ct));
        if (hit is not { } h)
            return ctx.Result.Fail(McStrings.Get("cmd.dig.too_far"));

        // Legacy Dig.cs:79: the look-at form reports the block's own coordinates, not the centred ones.
        return Send(ctx, h.Position, h.BlockId, h.Position.X, h.Position.Y, h.Position.Z);
    }

    private int DigAt(CommandContext ctx, CommandLocation location)
    {
        if (!ctx.TerrainEnabled)
            return ctx.Result.Set(CmdStatus.FailNeedTerrain);

        if (!ctx.InSession)
            return ctx.Result.Fail(WorldCommandText.NotConnected(ctx));

        PlayerPose pose = ctx.Run(ct => ctx.Game.Movement.GetPoseAsync(ct));
        Vec3d target = location.ToAbsolute(pose.Position, pose.Yaw, pose.Pitch);

        // Legacy Dig.cs:57-58: eye-to-target squared distance against a flat 25, measured on the requested (unfloored) coordinates.
        if ((target - pose.EyePosition).LengthSqr() > 25)
            return ctx.Result.Fail(McStrings.Get("cmd.dig.too_far"));

        BlockPos block = BlockPos.Containing(target);
        BlockInfo info = ctx.Run(ct => ctx.Game.World.GetBlockAsync(block, ct));
        if (info.IsAir)
            return ctx.Result.Fail(McStrings.Get("cmd.dig.no_block"));

        if (TryQueue(ctx, block) is int queued)
            return queued;

        // Aim through the same view ray as the look-at form so the transmitted face matches the visible surface and an intervening block prevents the dig.
        if (ctx.Run(ct => WorldCommandText.AimAsync(ctx, block, ct)) is null)
            return ctx.Result.Fail(CommandStrings.BlockUnreachable(WorldCommandText.Block(block)));

        // Preserve the coordinate form's reported position (X/Z centred, Y untouched).
        return Send(ctx, block, info.BlockId, Math.Floor(target.X) + 0.5, target.Y, Math.Floor(target.Z) + 0.5);
    }

    private int? RejectBusy(CommandContext ctx)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _attack is null ? null : ctx.Result.Fail(CommandStrings.DigAlreadyRunning(ctx.Commands.ActivePrefix));
        }
    }

    /// <summary>Adds a dig behind the running one, or returns null when nothing is running. Aiming waits until its turn, because looking away would release the running dig.</summary>
    private int? TryQueue(CommandContext ctx, BlockPos block)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_attack is null)
                return null;
            if (_attack.Position == block || _queue.Any(waiting => waiting.Position == block))
                return ctx.Result.Fail(CommandStrings.DigAlreadyRunning(ctx.Commands.ActivePrefix));
            if (_queue.Count >= MaxQueued)
                return ctx.Result.Fail(CommandStrings.DigQueueFull(ctx.Commands.ActivePrefix));
            _queue.Enqueue(new Attack(ctx, block));
            return ctx.Result.Ok(CommandStrings.DigQueued(WorldCommandText.Block(block), ctx.Commands.ActivePrefix));
        }
    }

    private int Send(CommandContext ctx, BlockPos block, string blockId, double reportX, double reportY, double reportZ)
    {
        ctx.Cancellation.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_attack is not null)
                return ctx.Result.Fail(CommandStrings.DigAlreadyRunning(ctx.Commands.ActivePrefix));
            var attack = new Attack(ctx, block);
            _attack = attack;
            try
            {
                // Resolve and start the facade action now, before returning control to a host that may reconnect.
                Task<DigOutcome> work = ctx.Game.World.DigBlockInViewAsync(block, ct: attack.Cancellation.Token);
                _worker = Task.Run(() => WorkAsync(attack, work));
            }
            catch
            {
                _attack = null;
                attack.Cancellation.Dispose();
                throw;
            }
        }
        return ctx.Result.Ok(McStrings.Format(
            "cmd.dig.dig", reportX, reportY, reportZ, WorldCommandText.BlockName(ctx, blockId)));
    }

    /// <summary>Observes the running dig, then runs the queued ones in order.</summary>
    private async Task WorkAsync(Attack attack, Task<DigOutcome> work)
    {
        bool keepQueue = await ObserveAsync(attack, work).ConfigureAwait(false);
        while (Next(attack, keepQueue) is { } next)
        {
            attack = next;
            keepQueue = await ObserveAsync(attack, DigQueuedAsync(attack)).ConfigureAwait(false);
        }
    }

    private Attack? Next(Attack finished, bool keepQueue)
    {
        lock (_gate)
        {
            finished.Cancellation.Dispose();
            if (!keepQueue)
                ClearQueue();
            _queue.TryDequeue(out _attack);
            return _attack;
        }
    }

    private void ClearQueue()
    {
        while (_queue.TryDequeue(out Attack? waiting))
            waiting.Cancellation.Dispose();
    }

    private static async Task<DigOutcome> DigQueuedAsync(Attack attack)
    {
        CancellationToken ct = attack.Cancellation.Token;
        CommandContext ctx = attack.Context;
        if ((await ctx.Game.World.GetBlockAsync(attack.Position, ct).ConfigureAwait(false)).IsAir)
            return DigOutcome.Broken;
        if (await WorldCommandText.AimAsync(ctx, attack.Position, ct).ConfigureAwait(false) is null)
            throw new BlockUnreachableException();
        return await ctx.Game.World.DigBlockInViewAsync(attack.Position, ct: ct).ConfigureAwait(false);
    }

    private sealed class BlockUnreachableException : Exception;

    /// <summary>Waits for one dig and reports any result other than a broken block. Returns whether the queued digs can still run.</summary>
    private static async Task<bool> ObserveAsync(Attack attack, Task<DigOutcome> work)
    {
        CommandContext ctx = attack.Context;
        string position = WorldCommandText.Block(attack.Position);
        try
        {
            DigOutcome outcome = await work.ConfigureAwait(false);
            if (outcome != DigOutcome.Broken)
                Report(attack, outcome == DigOutcome.NotBroken ? CommandStrings.DigNotBroken(position) : CommandStrings.DigUnconfirmed(position));
            return true;
        }
        catch (BlockUnreachableException)
        {
            Report(attack, CommandStrings.BlockUnreachable(position));
            return true;
        }
        catch (OperationCanceledException) when (attack.Cancellation.IsCancellationRequested)
        {
            // The caller released its own dig.
            return true;
        }
        catch (OperationCanceledException error) when (error.CancellationToken.IsCancellationRequested)
        {
            // Session teardown also releases the request. Only a live session lost sight of the block.
            if (!await IsSessionLiveAsync(ctx).ConfigureAwait(false))
                return false;
            Report(attack, CommandStrings.DigReleased(position));
            return true;
        }
        catch (Exception error)
        {
            ctx.Logger.LogWarning(error, "The block attack at {Position} failed.", attack.Position);
            try
            {
                ctx.ReportBackgroundFault?.Invoke(error);
            }
            catch (Exception subscriberError)
            {
                ctx.Logger.LogError(subscriberError, "A block-attack fault subscriber threw at {Position}.", attack.Position);
            }
            Report(attack, McStrings.Get("cmd.dig.fail"));
            return false;
        }
    }

    private static async Task<bool> IsSessionLiveAsync(CommandContext ctx)
    {
        try
        {
            if (!ctx.InSession)
                return false;
            await ctx.Game.Movement.GetPoseAsync().ConfigureAwait(false);
            return ctx.InSession;
        }
        catch (Exception error) when (error is DmcbkClientException or InvalidOperationException or OperationCanceledException)
        {
            return false;
        }
    }

    private static void Report(Attack attack, string message)
    {
        try
        {
            attack.Context.Client.CommandOutput.WriteLine(message);
        }
        catch (Exception error)
        {
            attack.Context.Logger.LogError(error, "Could not report the block attack at {Position}.", attack.Position);
        }
    }

    private int Stop(CommandContext ctx)
    {
        BlockPos? position = ctx.Run<BlockPos?>(StopHeldAttackAsync);
        return ctx.Result.Ok(position is { } block
            ? McStrings.Format("cmd.dig.cancel", WorldCommandText.Block(block))
            : CommandStrings.DigNotRunning);
    }

    private async Task<BlockPos?> StopHeldAttackAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Attack? attack;
        Task worker;
        lock (_gate)
        {
            ClearQueue();
            attack = _attack;
            attack?.Cancellation.Cancel();
            worker = _worker;
        }
        if (attack is null)
            return null;
        await worker.WaitAsync(ct).ConfigureAwait(false);
        return attack.Position;
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            return new ValueTask(_disposeTask ??= StopHeldAttackAsync(CancellationToken.None));
        }
    }
}
