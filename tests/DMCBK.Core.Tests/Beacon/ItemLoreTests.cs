using System.Diagnostics.CodeAnalysis;
using DMCBK.Core.Beacon;
using DMCBK.Core.Commands;
using DMCBK.Core.Tests.Fakes;
using DMCBK.Testing.Server;
using Microsoft.Extensions.Logging.Abstractions;
using Umpk;
using Umpk.Data.Java;
using Umpk.Game.Inventory;
using Umpk.Game.Items;
using Umpk.Game.Items.Components;
using Umpk.Nbt;
using Umpk.Protocol.Java;
using Umpk.Protocol.Java.Packets;
using Umpk.Text;
using Xunit;

namespace DMCBK.Core.Tests.Beacon;

/// <summary>
/// Item lore from the wire to a script, on each lore format: plain NBT strings (before 1.14), JSON strings in NBT (1.14 to 1.20.4) and the <c>minecraft:lore</c> component (1.20.5 and later).
/// The packets cross the real codecs because a pre-1.20.5 stack keeps its lore in the raw NBT compound, which a hand-built component stack does not show.
/// </summary>
public sealed class ItemLoreTests
{
    private const int LoreSlot = 10;
    private const int PlainSlot = 11;

    private static readonly string[] ShopLore = ["Price: 250 coins", "Stock: 12"];

    public static TheoryData<string> Versions => new() { "1.12.2", "1.13.2", "1.14", "1.16.5", "1.20.4", "1.20.6", "1.21.5", "26.2" };

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task PlayerInventory_LoreReachesTheApiTheSlotRecordAndBothSelectors(string versionName)
    {
        await using LoreSession session = await LoreSession.StartAsync(versionName);
        await session.SendSlotAsync(0, LoreSlot, session.Stack("diamond", session.ShopLines()));
        await session.SendSlotAsync(0, PlainSlot, session.Stack("dirt"));
        await session.WaitForAsync(() => session.Host.InventorySlots is { Count: > PlainSlot } slots && slots[PlainSlot].Count > 0);

        PlayerInventorySnapshot inventory = await session.Client.Game.Inventory.GetPlayerInventoryAsync(session.Token);
        Assert.Equal(ShopLore, inventory.Slots[LoreSlot].Lore);
        Assert.Empty(inventory.Slots[PlainSlot].Lore);

        Assert.Equal(ShopLore, session.Host.InventorySlots[LoreSlot].Lore);
        Assert.Null(session.Host.InventorySlots[PlainSlot].Lore);

        Assert.Equal("Price: 250 coins/Stock: 12", await session.ShowAsync($"join(inv.list()[{LoreSlot}].lore, \"/\")"));
        Assert.Equal("no", await session.ShowAsync($"inv.list()[{PlainSlot}].lore is set"));
        Assert.Equal($"[{LoreSlot}]", await session.ShowAsync("inv.find_all({lore_contains: \"PRICE\"})"));
        Assert.Equal($"[{LoreSlot}]", await session.ShowAsync("inv.find_all({lore_matches: \"^Stock: [0-9]+$\"})"));
        Assert.Equal("[]", await session.ShowAsync("inv.find_all({lore_matches: \"^Stock: [a-z]+$\"})"));
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task OpenContainer_SlotsCarryLore(string versionName)
    {
        await using LoreSession session = await LoreSession.StartAsync(versionName);
        await session.OpenChestAsync(session.Stack("diamond", session.ShopLines()), session.Stack("dirt"));

        Assert.Equal("Price: 250 coins/Stock: 12", await session.ShowAsync("join(inv.container().slots[0].lore, \"/\")"));
        Assert.Equal("no", await session.ShowAsync("inv.container().slots[1].lore is set"));
    }

    [Theory]
    [InlineData("1.16.5")]
    [InlineData("1.21.5")]
    public async Task WornArmorAndHeldItem_CarryLore(string versionName)
    {
        const int headSlot = 5, firstHotbarSlot = 36;
        await using LoreSession session = await LoreSession.StartAsync(versionName);
        await session.SendSlotAsync(0, headSlot, session.Stack("diamond_helmet", session.ShopLines()));
        await session.SendSlotAsync(0, firstHotbarSlot, session.Stack("diamond", session.ShopLines()));
        await session.WaitForAsync(() => session.Host.InventorySlots is { Count: > firstHotbarSlot } slots && slots[firstHotbarSlot].Count > 0);

        Assert.Equal(ShopLore, session.Host.ArmorSlots["head"]!.Lore);
        ItemStackInfo? held = await session.Client.Game.Player.GetHeldItemAsync(session.Token);
        Assert.Equal(ShopLore, held!.Lore);
    }

    [Theory]
    [InlineData("1.16.5")]
    [InlineData("1.21.5")]
    public async Task TradeOffers_CarryLore(string versionName)
    {
        await using LoreSession session = await LoreSession.StartAsync(versionName);
        await session.OpenMerchantAsync(session.Stack("emerald"), session.Stack("diamond", session.ShopLines()));

        Assert.Equal("Price: 250 coins/Stock: 12", await session.ShowAsync("join(trade.list()[0].result.lore, \"/\")"));
        Assert.Equal("no", await session.ShowAsync("trade.list()[0].first.lore is set"));
    }

    [Fact]
    public void ModernLore_RendersTranslationsAndNestedText()
    {
        ItemStack stack = NewStack(770, "diamond").With(DataComponents.Lore, new LoreComponent(
        [
            new Component(new TextContent("Price: "), Style.Empty, [Component.Text("250")]),
            Component.Translatable("shop.stock", Component.Text("12")),
            Component.Text(string.Empty),
        ]));

        ItemStackInfo info = ItemStackInfo.From(stack, new ShopTranslations(), 770);

        Assert.Equal(["Price: 250", "Stock: 12", ""], info.Lore);
    }

    /// <summary>Before 1.14 vanilla shows the string as it is, so text that is also valid JSON must keep its characters.</summary>
    [Theory]
    [InlineData(340)]
    [InlineData(404)]
    public void PlainNbtLore_IsNeverReadAsJson(int protocol)
    {
        string[] lines = ["\"A quoted legend\"", "[5]", "{\"text\":\"x\"}", "§6Gold"];

        Assert.Equal(lines, ItemStackInfo.From(LegacyStack(protocol, lines), null, protocol).Lore);
    }

    [Theory]
    [InlineData(477)]
    [InlineData(765)]
    public void JsonNbtLore_RendersComponents_AndKeepsMalformedText(int protocol)
    {
        ItemStack stack = LegacyStack(
            protocol,
            "{\"text\":\"Price: \",\"extra\":[{\"text\":\"250\",\"color\":\"gold\"}]}",
            "\"Quoted\"",
            "{\"translate\":\"shop.stock\",\"with\":[\"12\"]}",
            "not json");

        Assert.Equal(["Price: 250", "Quoted", "Stock: 12", "not json"], ItemStackInfo.From(stack, new ShopTranslations(), protocol).Lore);
    }

    /// <summary>The server controls this text, and one bad line must not fail the read of the whole inventory.</summary>
    [Theory]
    [InlineData("\"\\ud83d\"")]
    [InlineData("{\"text\":\"\\udc00\"}")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("")]
    public void UnreadableJsonNbtLore_FallsBackToTheRawText(string line)
        => Assert.Equal([line, "Stock: 12"], ItemStackInfo.From(LegacyStack(754, line, "\"Stock: 12\""), null, 754).Lore);

    [Fact]
    public void LegacyNbtWithoutLoreStrings_HasNoLore()
    {
        ItemStack stack = NewStack(754, "diamond");
        var nameOnly = new NbtCompound { ["display"] = new NbtCompound { ["Name"] = new NbtString("{\"text\":\"Shop\"}") } };
        var wrongType = new NbtCompound { ["display"] = new NbtCompound { ["Lore"] = new NbtString("not a list") } };

        Assert.Empty(ItemStackInfo.From(stack, null, 754).Lore);
        Assert.Empty(ItemStackInfo.From(stack.With(DataComponents.LegacyNbt, new LegacyNbtComponent(nameOnly)), null, 754).Lore);
        Assert.Empty(ItemStackInfo.From(stack.With(DataComponents.LegacyNbt, new LegacyNbtComponent(wrongType)), null, 754).Lore);
        Assert.Empty(ItemStackInfo.Empty.Lore);
    }

    internal static ItemStack NewStack(int protocol, string item)
        => new(JavaGameData.Registries(protocol).Items[Identifier.Minecraft(item)], 1);

    private static ItemStack LegacyStack(int protocol, params string[] lines)
        => NewStack(protocol, "diamond").With(DataComponents.LegacyNbt, LegacyLore(lines));

    private static LegacyNbtComponent LegacyLore(string[] lines)
    {
        var lore = new NbtList(NbtTagType.String);
        foreach (string line in lines)
            lore.Add(new NbtString(line));

        return new LegacyNbtComponent(new NbtCompound { ["display"] = new NbtCompound { ["Lore"] = lore } });
    }

    private sealed class ShopTranslations : ITranslationSource
    {
        public bool TryResolve(string key, [NotNullWhen(true)] out string? value)
        {
            value = key == "shop.stock" ? "Stock: %s" : null;
            return value is not null;
        }
    }

    /// <summary>A real client in play against the in-memory server, on a chosen version.</summary>
    internal sealed class LoreSession : IAsyncDisposable
    {
        private const int FirstConfigurationProtocol = 764;
        private const int FirstComponentProtocol = 766;
        private const int FirstJsonLoreProtocol = 477;

        private readonly CancellationTokenSource _deadline = new(McPluginSessionHarness.Budget);
        private readonly FakeJavaServer _server = FakeJavaServer.Create();
        private readonly string _root = Directory.CreateTempSubdirectory("dmcbk-lore-").FullName;
        private readonly JavaVersion _version;
        private readonly BeaconEngine _engine;

        private LoreSession(JavaVersion version)
        {
            _version = version;
            Client = McPluginSessionHarness.BuildClient(_server, "Tester", _root, NullLoggerFactory.Instance, version: version);
            Host = new BeaconClientHost(Client, () => false, () => { });
            _engine = new BeaconEngine(Host, new VirtualClock(), new SeededRng(1), new FuelBudget()) { Variables = new VariableStore() };
        }

        public Client Client { get; }

        public BeaconClientHost Host { get; }

        public CancellationToken Token => _deadline.Token;

        private int Protocol => _version.Version.Protocol;

        public static async Task<LoreSession> StartAsync(string versionName)
        {
            Assert.True(JavaVersions.TryGetByName(versionName, out JavaVersion version));
            var session = new LoreSession(version);
            Task starting = session.Client.StartAsync(session.Token);
            await session.DriveLoginAsync();
            await starting.WaitAsync(session.Token);
            return session;
        }

        public ItemStack Stack(string item, params string[] storedLines)
        {
            ItemStack stack = NewStack(Protocol, item);
            if (storedLines.Length == 0)
                return stack;

            return Protocol >= FirstComponentProtocol
                ? stack.With(DataComponents.Lore, new LoreComponent([.. storedLines.Select(Component.Text)]))
                : stack.With(DataComponents.LegacyNbt, LegacyLore(storedLines));
        }

        /// <summary>The shop lines in the form this version stores them.</summary>
        public string[] ShopLines()
            => Protocol is >= FirstJsonLoreProtocol and < FirstComponentProtocol
                ? ["{\"text\":\"Price: \",\"extra\":[{\"text\":\"250 coins\"}]}", "{\"text\":\"Stock: 12\"}"]
                : ShopLore;

        public Task SendSlotAsync(int window, int slot, ItemStack stack)
            => SendAsync(ProtocolPhase.Play, new ClientboundContainerSetSlotPacket(window, 0, slot, stack));

        public async Task OpenChestAsync(params ItemStack[] contents)
        {
            const int window = 1, chestSlots = 9, playerSlots = 36;
            bool stringType = Protocol < FirstJsonLoreProtocol;
            await SendAsync(ProtocolPhase.Play, new ClientboundOpenScreenPacket(
                window, stringType ? -1 : 0, Component.Text("Shop"), stringType ? "minecraft:chest" : null, stringType ? chestSlots : 0, null));
            var items = new ItemStack[chestSlots + playerSlots];
            Array.Fill(items, ItemStack.Empty);
            contents.CopyTo(items, 0);
            await SendAsync(ProtocolPhase.Play, new ClientboundContainerSetContentPacket(window, 1, items, ItemStack.Empty));
            await WaitForAsync(() => Host.OpenContainer is { Slots.Count: > 0 } open && open.Slots[0].Count > 0);
        }

        public async Task OpenMerchantAsync(ItemStack cost, ItemStack result, int specialPrice = 0)
        {
            const int window = 1;
            await SendAsync(ProtocolPhase.Play, new ClientboundOpenScreenPacket(window, JavaGameData.Registries(Protocol).MenuTypes[Identifier.Minecraft("merchant")].NetworkId, Component.Text("Trader"), null, 0, null));
            await SendAsync(ProtocolPhase.Play, new ClientboundMerchantOffersPacket(
                window, new MerchantOffers([new MerchantOffer(cost, cost, null, result, 0, 12, 1, 0f, specialPrice, 0)])));
            await WaitForAsync(() => Host.OpenTrades is { Count: > 0 });
        }

        public async Task WaitForAsync(Func<bool> condition)
        {
            while (!condition())
                await Task.Delay(10, Token);
        }

        public async Task<string> ShowAsync(string expression)
        {
            BeaconRunResult run = await _engine.RunScriptAsync("lore", $"# beacon 1\nshow {expression}\n");
            Assert.True(run.Success, run.Error?.Message ?? "run failed");
            return Assert.Single(run.LocalOutput);
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await _server.DisposeAsync();
            _deadline.Dispose();
            Directory.Delete(_root, recursive: true);
        }

        private async Task DriveLoginAsync()
        {
            await _server.NextFrameAsync(Token); // handshake
            _server.ServerConnection.SetPhase(ProtocolPhase.Login);
            await _server.NextFrameAsync(Token); // hello
            await SendAsync(ProtocolPhase.Login, new ClientboundLoginFinishedPacket(Guid.NewGuid(), "Tester", [], null));
            if (Protocol >= FirstConfigurationProtocol)
            {
                await _server.NextFrameAsync(Token); // login_acknowledged
                _server.ServerConnection.SetPhase(ProtocolPhase.Configuration);
                await _server.NextFrameAsync(Token); // client_information
                await SendAsync(ProtocolPhase.Configuration, new ClientboundFinishConfigurationPacket());
                await _server.NextFrameAsync(Token); // finish_configuration
            }

            _server.ServerConnection.SetPhase(ProtocolPhase.Play);
            await SendAsync(ProtocolPhase.Play, new ClientboundSetTimePacket(GameTime: 0, DayTime: 0, TickDayTime: false, ClockUpdates: []));
        }

        private Task SendAsync<TPacket>(ProtocolPhase phase, TPacket packet)
            where TPacket : class, IPacket
            => McPluginSessionHarness.SendAsync(_server, phase, packet, Token, _version);
    }
}
