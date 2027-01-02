using DMCBK.Core.Beacon;
using DMCBK.Core.Commands;
using DMCBK.Core.Tests.Fakes;
using DMCBK.Testing.Server;
using Umpk;
using Umpk.Client;
using Umpk.Data.Java;
using Umpk.Game.Entities;
using Umpk.Game.Inventory;
using Umpk.Game.Items;
using Umpk.Geometry;
using Umpk.Protocol.Java;
using Umpk.Protocol.Java.Codecs;
using Umpk.Protocol.Java.Packets;
using Umpk.Text;
using Xunit;

namespace DMCBK.Core.Tests.Beacon;

/// <summary>Villager, trade price, block property and biome facts from real packets through the client API and the script host.</summary>
public sealed class VillagerAndWorldFactsTests
{
    private const int Protocol = 770;
    private const int VillagerId = 4242;
    private const int VillagerDataIndex = 18;

    [Fact]
    public async Task AVillager_HasItsTypeProfessionAndLevel()
    {
        await using Session session = await Session.StartAsync();
        await session.SpawnAsync("villager");
        await session.SendAsync(new ClientboundSetEntityDataPacket(VillagerId, new EntityMetadataList(
            [new EntityDataEntry(VillagerDataIndex, MetadataValue.VillagerData(new VillagerData(6, 9, 5)))], [])));

        await session.WaitForAsync(async () => (await session.EntityAsync())?.Villager == new VillagerInfo("minecraft:taiga", "minecraft:librarian", 5));
        Assert.Equal(
            "minecraft:taiga minecraft:librarian 5",
            await session.ShowAsync($"set v to entities.by_id({VillagerId})\nshow \"{{v.villager_type}} {{v.villager_profession}} {{v.villager_level}}\""));
    }

    [Fact]
    public async Task AnotherEntity_HasNoVillagerFacts()
    {
        await using Session session = await Session.StartAsync();
        await session.SpawnAsync("zombie");

        await session.WaitForAsync(async () => await session.EntityAsync() is not null);
        Assert.Null((await session.EntityAsync())!.Villager);
        Assert.Equal(
            "none none none",
            await session.ShowAsync($"set v to entities.by_id({VillagerId})\nshow \"{{v.villager_type}} {{v.villager_profession}} {{v.villager_level}}\""));
    }

    [Theory]
    [InlineData(-3, 5, 9, true, false)]
    [InlineData(0, 10, 15, false, true)]
    [InlineData(0, 0, 10, false, false)]
    [InlineData(0, -8, 10, false, false)]
    [InlineData(-50, 0, 1, true, false)]
    [InlineData(0, 200, 64, false, true)]
    public async Task ATrade_ShowsItsBasePriceAndWhatChangedIt(int specialPrice, int demand, int price, bool discounted, bool markedUp)
    {
        const int window = 1, basePrice = 10;
        await using Session session = await Session.StartAsync();
        ItemStack cost = Session.Stack("emerald", basePrice), result = Session.Stack("bread", 1);
        await session.SendAsync(new ClientboundOpenScreenPacket(
            window, JavaGameData.Registries(Protocol).MenuTypes[Identifier.Minecraft("merchant")].NetworkId, Component.Text("Trader"), null, 0, null));
        await session.SendAsync(new ClientboundMerchantOffersPacket(
            window, new MerchantOffers([new MerchantOffer(cost, cost, null, result, 0, 12, 1, .05f, specialPrice, demand)])));
        await session.WaitForAsync(() => Task.FromResult(session.Host.OpenTrades is { Count: 1 }));

        TradeOfferInfo offer = Assert.Single((await session.Client.Game.Inventory.GetOpenContainerAsync(session.Token))!.Trades!);
        Assert.Equal((price, basePrice), (offer.FirstCost.Count, offer.BaseFirstCost!.Count));
        Assert.Equal((specialPrice, demand, .05f), (offer.SpecialPrice, offer.Demand, offer.PriceMultiplier));
        Assert.Equal((discounted, markedUp), (offer.IsDiscounted, offer.IsMarkedUp));
        Assert.Equal(
            $"{price} {basePrice} {specialPrice} {demand}",
            await session.ShowAsync("set o to trade.list()[0]\nshow \"{o.first.count} {o.base_first.count} {o.special_price} {o.demand}\""));
    }

    /// <summary>A 1.14 server sends the finished price, so the discount must not count twice. From 1.14.1 the server sends the base price.</summary>
    [Theory]
    [InlineData("1.14", 10)]
    [InlineData("1.14.1", 7)]
    [InlineData("1.14.4", 7)]
    public async Task ADiscount_CountsOnce(string version, int price)
    {
        await using ItemLoreTests.LoreSession session = await ItemLoreTests.LoreSession.StartAsync(version);
        await session.OpenMerchantAsync(session.Stack("emerald").WithCount(10), session.Stack("bread"), specialPrice: -3);

        var window = (await session.Client.Game.Inventory.GetOpenContainerAsync(session.Token))!;
        Assert.Equal(price, Assert.Single(window.Trades!).FirstCost.Count);
    }

    [Fact]
    public async Task ABlock_HasItsStateProperties()
    {
        var log = new BlockPos(1, 64, 1);
        var stone = new BlockPos(2, 64, 1);
        await using Session session = await Session.StartAsync();
        await session.LoadChunkAsync();
        await session.SendAsync(new ClientboundBlockUpdatePacket(log, JavaGameData.Registries(Protocol).Blocks[Identifier.Minecraft("oak_log")].Value.DefaultStateId));
        await session.SendAsync(new ClientboundBlockUpdatePacket(stone, JavaGameData.Registries(Protocol).Blocks[Identifier.Minecraft("stone")].Value.DefaultStateId));
        await session.WaitForAsync(async () => (await session.Client.Game.World.GetBlockAsync(stone, session.Token)).BlockId == "minecraft:stone");

        BlockInfo block = await session.Client.Game.World.GetBlockAsync(log, session.Token);
        Assert.Equal(new KeyValuePair<string, string>("axis", "y"), Assert.Single(block.Properties!));
        Assert.Null((await session.Client.Game.World.GetBlockAsync(stone, session.Token)).Properties);
        Assert.Equal("y", await session.ShowAsync("show world.block_at(1, 64, 1).properties.axis"));
        Assert.Equal("none", await session.ShowAsync("show world.block_at(2, 64, 1).properties"));
    }

    /// <summary>UMPK once named every biome plains. A server that names none must not produce an invented name.</summary>
    [Fact]
    public async Task ABiomeWithoutAName_IsNone()
    {
        await using Session session = await Session.StartAsync();
        await session.LoadChunkAsync();

        Assert.Null(await session.Client.Game.World.GetBiomeIdAsync(new BlockPos(1, 64, 1), session.Token));
        Assert.Equal("none", await session.ShowAsync("show world.biome_at(1, 64, 1)"));
    }

    private sealed class Session : IAsyncDisposable
    {
        private readonly CancellationTokenSource _deadline = new(McPluginSessionHarness.Budget);
        private readonly SchedulerFixture _fixture = SchedulerFixture.Create();
        private readonly BeaconEngine _engine;
        private UmpkClient? _connection;

        private Session()
        {
            _fixture.Client.ObserveSessionClients(value => _connection = value);
            Host = new BeaconClientHost(_fixture.Client, () => false, () => { });
            _engine = new BeaconEngine(Host, new VirtualClock(), new SeededRng(1), new FuelBudget()) { Variables = new VariableStore() };
        }

        public Client Client => _fixture.Client;

        public BeaconClientHost Host { get; }

        public CancellationToken Token => _deadline.Token;

        public static async Task<Session> StartAsync()
        {
            var session = new Session();
            await session._fixture.StartAndLoginAsync(session.Token);
            return session;
        }

        public static ItemStack Stack(string item, int count)
            => new(JavaGameData.Registries(Protocol).Items[Identifier.Minecraft(item)], count);

        public Task SendAsync<TPacket>(TPacket packet)
            where TPacket : class, IPacket
            => McPluginSessionHarness.SendAsync(_fixture.Server, ProtocolPhase.Play, packet, Token);

        public async Task LoadChunkAsync()
        {
            var spawn = new CommonPlayerSpawnInfo(0, "minecraft:overworld", 0, 0, -1, false, true, null, 0, 64);
            await SendAsync(new ClientboundLoginPacket(1, false, ["minecraft:overworld"], 5, 4, 4, false, true, false, spawn, OnlineMode: false, EnforcesSecureChat: false, Legacy: null));
            await McPluginSessionHarness.SendEmptyColumnAsync(_fixture.Server, _connection!, Token);
        }

        public Task SpawnAsync(string type)
            => SendAsync(new ClientboundAddEntityPacket(
                VillagerId, Guid.NewGuid(), JavaGameData.Registries(Protocol).EntityTypes[Identifier.Minecraft(type)].NetworkId, 0, 64, 0, 0, 0, 0, 0, 0, 0, 0, null));

        public Task<EntitySnapshot?> EntityAsync() => Client.Game.Entities.ByIdAsync(VillagerId, Token);

        public async Task WaitForAsync(Func<Task<bool>> condition)
        {
            while (!await condition())
                await Task.Delay(10, Token);
        }

        public async Task<string> ShowAsync(string body)
        {
            BeaconRunResult run = await _engine.RunScriptAsync("facts", $"# beacon 1\n{body}\n");
            Assert.True(run.Success, run.Error?.Message ?? "run failed");
            return Assert.Single(run.LocalOutput);
        }

        public async ValueTask DisposeAsync()
        {
            await _fixture.DisposeAsync();
            _deadline.Dispose();
        }
    }
}
