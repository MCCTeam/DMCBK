using Umpk;
using Umpk.Data.Java;
using Umpk.Game.Items;
using Umpk.Game.Items.Components;
using Umpk.Nbt;
using Umpk.Text;
using Umpk.Text.Serialization;

namespace DMCBK.Core;

/// <summary>
/// A host-facing, immutable view of one item stack: the registry id, count, and the higher-level facts UMPK decodes from the unified component map (custom name, durability, enchantments), plus the raw list of present component ids for hosts that want the full picture.
/// Era-neutral: on versions before 1.20.5 the name, damage and enchantments come from the stack's NBT, in the format of that version.
/// Air/empty stacks report <see cref="IsEmpty"/> and an empty <see cref="ItemId"/>.
/// </summary>
/// <param name="ItemId">The namespaced item id (for example <c>minecraft:diamond_sword</c>); empty for air.</param>
/// <param name="Count">The stack count.</param>
/// <param name="IsEmpty">True when the stack is air or has a non-positive count.</param>
/// <param name="CustomName">The rendered custom display name, or null when unset.</param>
/// <param name="Damage">The accumulated durability damage (0 when undamaged or not damageable).</param>
/// <param name="MaxDamage">The maximum durability (0 when the item is not damageable or the stack does not carry it, which is always the case before 1.20.5).</param>
/// <param name="Enchantments">The applied enchantments as (id, level) pairs.</param>
/// <param name="ComponentIds">The namespaced ids of every data component present on the stack.</param>
public sealed record ItemStackInfo(
    string ItemId,
    int Count,
    bool IsEmpty,
    string? CustomName,
    int Damage,
    int MaxDamage,
    IReadOnlyList<ItemEnchantmentInfo> Enchantments,
    IReadOnlyList<string> ComponentIds)
{
    /// <summary>
    /// The decoded book content when the stack is a written or writable book, else null.
    /// Era-neutral: UMPK reads it from the 1.20.5+ structured components or the pre-1.20.5 NBT compound, so a caller never branches on the item era.
    /// Declared outside the positional parameter list so the record's constructor stays source-compatible for hosts that build a view by hand.
    /// </summary>
    public BookContentInfo? Book { get; init; }

    /// <summary>
    /// The tooltip lore flattened to plain text, one entry per line in tooltip order; empty when the stack has none.
    /// Era-neutral: it comes from the 1.20.5+ <c>minecraft:lore</c> component or the pre-1.20.5 <c>display.Lore</c> NBT.
    /// Section-sign formatting codes that the server wrote into the text stay in the line, as they do in <see cref="CustomName"/>.
    /// Declared outside the positional parameter list for the same reason as <see cref="Book"/>.
    /// </summary>
    public IReadOnlyList<string> Lore { get; init; } = [];

    /// <summary>The first protocol (1.14) whose <c>display.Lore</c> strings hold JSON text components. Older versions show the strings as they are.</summary>
    private const int FirstJsonLoreProtocol = 477;

    /// <summary>The first protocol (1.13) with JSON names, string enchantment ids and durability damage in NBT. Older versions use plain names, numeric ids and a separate damage field on the wire.</summary>
    private const int FlatteningProtocol = 393;

    /// <summary>The numeric enchantment ids that vanilla added between 1.9 and 1.11.1. UMPK's table stops at the 1.8 ids.</summary>
    private static readonly Dictionary<int, string> LaterNumericEnchantments = new()
    {
        [9] = "frost_walker",
        [10] = "binding_curse",
        [22] = "sweeping",
        [70] = "mending",
        [71] = "vanishing_curse",
    };

    /// <summary>The shared empty (air) stack view.</summary>
    public static ItemStackInfo Empty { get; } =
        new(string.Empty, 0, true, null, 0, 0, [], []);

    /// <summary>Projects a stack that <paramref name="client"/>'s session decoded.</summary>
    internal static ItemStackInfo From(ItemStack stack, ITranslationSource? translations, Umpk.Client.UmpkClient client)
        => From(stack, translations, client.Session?.Version.Version.Protocol ?? 0);

    /// <summary>Projects a UMPK <see cref="ItemStack"/> into a host-facing view, rendering names and lore via translations.</summary>
    /// <param name="stack">The stack to project.</param>
    /// <param name="translations">The translation source, or null to render keys.</param>
    /// <param name="protocol">The session's protocol number. It selects the format of pre-1.20.5 NBT, which the stack itself does not record.</param>
    internal static ItemStackInfo From(ItemStack stack, ITranslationSource? translations, int protocol)
    {
        ArgumentNullException.ThrowIfNull(stack);
        if (stack.IsEmpty)
            return Empty;

        // The wire codecs leave a pre-1.20.5 stack's NBT unbridged, so UMPK's structured properties do not see it.
        NbtCompound? legacy = stack.Components.TryGet(DataComponents.LegacyNbt, out LegacyNbtComponent? component) ? component.Nbt : null;

        var componentIds = new List<string>();
        foreach (DataComponentEntry entry in stack.Components.Effective)
            componentIds.Add(entry.Type.Id.ToString());

        return new ItemStackInfo(
            stack.Item.Id.ToString(),
            stack.Count,
            false,
            stack.CustomName is { } name ? name.ToPlainText(translations) : ProjectLegacyName(legacy, translations, protocol),
            stack.Damage != 0 || protocol < FlatteningProtocol ? stack.Damage : legacy?.GetInt("Damage") ?? 0,
            stack.MaxDamage,
            ProjectEnchantments(stack, legacy, protocol),
            componentIds)
        {
            Book = ProjectBook(stack.Book, translations),
            Lore = ProjectLore(stack, legacy, translations, protocol),
        };
    }

    private static string? ProjectLegacyName(NbtCompound? legacy, ITranslationSource? translations, int protocol)
    {
        if (legacy?.GetCompound("display") is not { } display || !display.TryGet("Name", out NbtString? stored))
            return null;

        // Vanilla ignores a JSON name that it cannot parse and shows the item's own name.
        return protocol < FlatteningProtocol ? stored.Value : RenderLegacyJson(stored.Value, translations);
    }

    private static List<ItemEnchantmentInfo> ProjectEnchantments(ItemStack stack, NbtCompound? legacy, int protocol)
    {
        List<ItemEnchantmentInfo> enchantments =
            [.. stack.Enchantments.Select(entry => new ItemEnchantmentInfo(entry.Enchantment.Id.ToString(), entry.Level))];
        if (enchantments.Count > 0 || legacy?.GetList(protocol < FlatteningProtocol ? "ench" : "Enchantments") is not { } stored)
            return enchantments;

        foreach (NbtCompound entry in stored.OfType<NbtCompound>())
        {
            if (TryReadEnchantmentId(entry, protocol, out Identifier id))
                enchantments.Add(new ItemEnchantmentInfo(id.ToString(), entry.GetInt("lvl")));
        }

        return enchantments;
    }

    private static bool TryReadEnchantmentId(NbtCompound entry, int protocol, out Identifier id)
    {
        if (protocol >= FlatteningProtocol)
            return Identifier.TryParse(entry.GetString("id"), out id);

        int number = entry.TryGet("id", out NbtNumeric? stored) ? stored.AsInt : -1;
        if (LaterNumericEnchantments.TryGetValue(number, out string? path))
        {
            id = Identifier.Minecraft(path);
            return true;
        }

        return JavaGameData.LegacyItemBridgeSource.TryMapEnchantmentId(JavaGameData.LegacyItemBridgeEra, number, out id);
    }

    private static IReadOnlyList<string> ProjectLore(ItemStack stack, NbtCompound? legacy, ITranslationSource? translations, int protocol)
    {
        if (stack.Lore.Count > 0)
            return [.. stack.Lore.Select(line => line.ToPlainText(translations))];

        if (legacy?.GetCompound("display")?.GetList("Lore") is not { } stored)
            return [];

        return [.. stored.OfType<NbtString>().Select(line =>
            protocol < FirstJsonLoreProtocol ? line.Value : RenderLegacyJson(line.Value, translations) ?? line.Value)];
    }

    /// <summary>Renders a JSON text component, or returns null when the text is not one. The server controls this text, and one bad string must not fail the whole inventory read.</summary>
    private static string? RenderLegacyJson(string json, ITranslationSource? translations)
    {
        try
        {
            return ComponentJson.Parse(json, ComponentWireEra.Legacy).ToPlainText(translations);
        }
        catch (Exception ex) when (ex is ComponentFormatException or InvalidOperationException)
        {
            // The JSON reader reports an unpaired surrogate escape as InvalidOperationException.
            return null;
        }
    }

    private static BookContentInfo? ProjectBook(BookContent? book, ITranslationSource? translations)
    {
        if (book is null)
            return null;

        var pages = new List<string>(book.Pages.Count);
        foreach (BookContentPage page in book.Pages)
            pages.Add(page.Text.ToPlainText(translations));

        return new BookContentInfo(
            book.IsSigned, book.Title, book.Author, book.Generation, book.Resolved, pages);
    }
}

/// <summary>
/// The decoded content of a book stack, flattened to plain text for a text host.
/// Covers both item eras: 1.20.5+ written/writable book components and the pre-1.20.5 <c>pages</c>/<c>title</c>/<c>author</c> NBT.
/// </summary>
/// <param name="IsSigned">True for a written (signed) book, false for a book and quill.</param>
/// <param name="Title">The title, or null when the book is unsigned.</param>
/// <param name="Author">The author, or null when the book is unsigned.</param>
/// <param name="Generation">The copy generation (0 original, 1 copy, 2 copy of a copy, 3 tattered).</param>
/// <param name="Resolved">Whether the server has resolved the pages.</param>
/// <param name="Pages">The pages in order, flattened to plain text.</param>
public sealed record BookContentInfo(
    bool IsSigned,
    string? Title,
    string? Author,
    int Generation,
    bool Resolved,
    IReadOnlyList<string> Pages);

/// <summary>One enchantment on an item stack.</summary>
/// <param name="EnchantmentId">The namespaced enchantment id (for example <c>minecraft:sharpness</c>).</param>
/// <param name="Level">The enchantment level (1-based).</param>
public sealed record ItemEnchantmentInfo(string EnchantmentId, int Level);
