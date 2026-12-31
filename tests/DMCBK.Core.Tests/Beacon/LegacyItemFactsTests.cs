using System.Diagnostics.CodeAnalysis;
using DMCBK.Core.Beacon;
using Umpk.Game.Items;
using Umpk.Game.Items.Components;
using Umpk.Nbt;
using Umpk.Text;
using Xunit;

namespace DMCBK.Core.Tests.Beacon;

/// <summary>
/// The custom name, enchantments and damage of a pre-1.20.5 stack, which arrive as raw NBT.
/// The formats changed in 1.13 (protocol 393): the name became JSON, enchantment ids became strings, and damage moved from its own wire field into the NBT.
/// </summary>
public sealed class LegacyItemFactsTests
{
    private const int Slot = 10;

    [Theory]
    [InlineData("1.9")]
    [InlineData("1.12.2")]
    [InlineData("1.13")]
    [InlineData("1.13.2")]
    [InlineData("1.16.5")]
    [InlineData("1.20.1")]
    [InlineData("1.20.4")]
    public async Task InventoryRead_CarriesNameEnchantmentsAndDamage(string versionName)
    {
        await using ItemLoreTests.LoreSession session = await ItemLoreTests.LoreSession.StartAsync(versionName);
        bool flattened = versionName is not ("1.9" or "1.12.2");
        ItemStack sword = session.Stack("diamond_sword");
        NbtCompound nbt = flattened
            ? new NbtCompound
            {
                ["display"] = new NbtCompound { ["Name"] = new NbtString("{\"text\":\"Shop \",\"extra\":[{\"text\":\"Blade\"}]}") },
                ["Enchantments"] = Enchantments((new NbtString("minecraft:sharpness"), 5), (new NbtString("minecraft:unbreaking"), 3)),
                ["Damage"] = new NbtInt(7),
            }
            : new NbtCompound
            {
                ["display"] = new NbtCompound { ["Name"] = new NbtString("Shop Blade") },
                ["ench"] = Enchantments((new NbtShort(16), 5), (new NbtShort(34), 3)),
            };
        sword = sword.With(DataComponents.LegacyNbt, new LegacyNbtComponent(nbt));
        if (!flattened)
            sword = sword.With(DataComponents.Damage, new DamageComponent(7));

        await session.SendSlotAsync(0, Slot, sword);
        await session.WaitForAsync(() => session.Host.InventorySlots is { Count: > Slot } slots && slots[Slot].Count > 0);

        ItemStackInfo item = (await session.Client.Game.Inventory.GetPlayerInventoryAsync(session.Token)).Slots[Slot];
        Assert.Equal("Shop Blade", item.CustomName);
        Assert.Equal(7, item.Damage);
        Assert.Equal([new("minecraft:sharpness", 5), new("minecraft:unbreaking", 3)], item.Enchantments);
        Assert.Equal("Shop Blade", await session.ShowAsync($"inv.list()[{Slot}].name"));
        Assert.Equal($"[{Slot}]", await session.ShowAsync("inv.find_all({\"named\": yes})"));
        Assert.Equal($"[{Slot}]", await session.ShowAsync("inv.find_all({name_contains: \"blade\"})"));
    }

    /// <summary>Before 1.13 vanilla shows the string as it is, so text that is also valid JSON must keep its characters.</summary>
    [Theory]
    [InlineData(340, "{\"text\":\"Shop\"}", "{\"text\":\"Shop\"}")]
    [InlineData(340, "§6Shop", "§6Shop")]
    [InlineData(393, "{\"text\":\"Shop\"}", "Shop")]
    [InlineData(404, "{\"translate\":\"shop.name\"}", "Shop")]
    [InlineData(765, "\"Shop\"", "Shop")]
    public void Name_UsesTheFormatOfTheVersion(int protocol, string stored, string expected)
        => Assert.Equal(expected, Read(protocol, Named(stored)).CustomName);

    /// <summary>Vanilla ignores a name that it cannot parse and shows the item's own name. The read of the inventory must not fail.</summary>
    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("")]
    [InlineData("\"\\ud83d\"")]
    public void UnreadableJsonName_IsIgnored(string stored)
        => Assert.Null(Read(754, Named(stored)).CustomName);

    /// <summary>These numeric ids came after 1.8: frost walker and mending in 1.9, the curses in 1.11, sweeping in 1.11.1.</summary>
    [Fact]
    public void NumericEnchantments_CoverTheIdsAddedAfter18_AndSkipUnknownIds()
    {
        var nbt = new NbtCompound
        {
            ["ench"] = Enchantments(
                (new NbtShort(9), 2), (new NbtShort(10), 1), (new NbtShort(22), 3), (new NbtShort(70), 1), (new NbtShort(71), 1), (new NbtShort(999), 1)),
        };

        Assert.Equal(
            [
                new("minecraft:frost_walker", 2), new("minecraft:binding_curse", 1), new("minecraft:sweeping", 3),
                new("minecraft:mending", 1), new("minecraft:vanishing_curse", 1),
            ],
            Read(340, nbt).Enchantments);
    }

    [Fact]
    public void StringEnchantments_KeepUnknownNames_AndSkipUnreadableIds()
    {
        var nbt = new NbtCompound
        {
            ["Enchantments"] = Enchantments(
                (new NbtString("sharpness"), 1), (new NbtString("shop:glow"), 2), (new NbtString("Not An Id!"), 3), (new NbtShort(16), 4)),
        };

        Assert.Equal([new("minecraft:sharpness", 1), new("shop:glow", 2)], Read(754, nbt).Enchantments);
    }

    /// <summary>Vanilla reads one key per version, so a key from the other format has no effect.</summary>
    [Fact]
    public void KeysOfTheOtherFormat_AreIgnored()
    {
        ItemStackInfo old = Read(340, new NbtCompound
        {
            ["Damage"] = new NbtInt(7),
            ["Enchantments"] = Enchantments((new NbtString("minecraft:sharpness"), 5)),
        });
        ItemStackInfo flattened = Read(754, new NbtCompound { ["ench"] = Enchantments((new NbtShort(16), 5)) });

        Assert.Equal(0, old.Damage);
        Assert.Empty(old.Enchantments);
        Assert.Empty(flattened.Enchantments);
    }

    [Fact]
    public void WrongTagTypes_ReadAsAbsent()
    {
        ItemStackInfo info = Read(754, new NbtCompound
        {
            ["display"] = new NbtCompound { ["Name"] = new NbtInt(1) },
            ["Enchantments"] = new NbtString("sharpness"),
            ["Damage"] = new NbtString("7"),
        });

        Assert.Null(info.CustomName);
        Assert.Empty(info.Enchantments);
        Assert.Equal(0, info.Damage);
    }

    private static ItemStackInfo Read(int protocol, NbtCompound nbt)
        => ItemStackInfo.From(
            ItemLoreTests.NewStack(protocol, "diamond_sword").With(DataComponents.LegacyNbt, new LegacyNbtComponent(nbt)),
            new ShopTranslations(),
            protocol);

    private static NbtCompound Named(string stored)
        => new() { ["display"] = new NbtCompound { ["Name"] = new NbtString(stored) } };

    private static NbtList Enchantments(params (NbtTag Id, short Level)[] entries)
    {
        var list = new NbtList(NbtTagType.Compound);
        foreach ((NbtTag id, short level) in entries)
            list.Add(new NbtCompound { ["id"] = id, ["lvl"] = new NbtShort(level) });

        return list;
    }

    private sealed class ShopTranslations : ITranslationSource
    {
        public bool TryResolve(string key, [NotNullWhen(true)] out string? value)
        {
            value = key == "shop.name" ? "Shop" : null;
            return value is not null;
        }
    }
}
