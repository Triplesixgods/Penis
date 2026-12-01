using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using GameServer.Core.Protocol.Instance;
using GameServer.Core.World;
using GameServer.Modding;
using LocalExile.Client.ServerBridge;
using UniversalItemEditor;

public sealed class EditorServer : IMod, IDisposable
{
    const int PageSize = 12;
    const ItemInfluence InfluenceMask = (ItemInfluence)63;
    readonly ConcurrentDictionary<string, EditSession> sessions = new();
    readonly List<IDisposable> handlers = [];
    LocalExileGatewayHost host = null!;
    IModContext context = null!;

    sealed record EditSession(Guid Ticket, Player Player, ItemAddress Address, AccountStash? Stash, int? Tab,
        byte Row, InventoryItem Original);

    sealed class EditError(string message) : Exception(message);

    public void Load(IModContext mod)
    {
        context = mod;
        host = LocalExileGatewayHost.Create(mod, builder => builder.OnPlayerLeaving((left, cancellation) =>
        {
            sessions.TryRemove(left.ConnectionId, out _);
            return Task.CompletedTask;
        }));
        handlers.Add(host.Bridge.On<OpenEditor>(EditorProtocol.Id, Open));
        handlers.Add(host.Bridge.On<FindMods>(EditorProtocol.Id, SearchMods));
        handlers.Add(host.Bridge.On<FindBases>(EditorProtocol.Id, SearchBases));
        handlers.Add(host.Bridge.On<PreviewItem>(EditorProtocol.Id, Preview));
        handlers.Add(host.Bridge.On<ApplyItem>(EditorProtocol.Id, Apply));
    }

    public void Dispose()
    {
        foreach (var registration in handlers) registration.Dispose();
        host?.Dispose();
        sessions.Clear();
    }

    Player ActivePlayer(IClientSession client)
    {
        if (context.Lifetime.Stopping.IsCancellationRequested || !client.HasNativeHost
            || !host.TryGetPlayer(client.ConnectionId, out var value) || value is not Player { Closed: false } player)
            throw new EditError("Reconnect to LocalExile with Client Extender.");
        return player;
    }

    EditSession Session(IClientSession client, Guid ticket)
    {
        var player = ActivePlayer(client);
        if (!sessions.TryGetValue(client.ConnectionId, out var edit) || edit.Ticket != ticket || edit.Player != player)
            throw new EditError("The editor session expired. Reopen the item.");
        return edit;
    }

    static EditSession Locate(Player player, ItemAddress address)
    {
        var items = Game.ItemsOf(player);
        var stash = Game.PersonalStashOf(player);
        int? tab = stash.TabOf(address.Inventory);
        byte row = address.Inventory == PlayerInventories.InventoryId(PlayerInventories.ExpandedInventory)
            ? PlayerInventories.ExpandedInventory : PlayerInventories.MainInventory;
        if (tab is null && address.Inventory != PlayerInventories.InventoryId(row))
            throw new EditError("Move the item to your backpack or a personal stash tab.");
        var list = tab is int t ? stash.Inventory(t).Items : items.Items(row);
        var entry = list.FirstOrDefault(item => item.Id == address.Item);
        var catalog = Game.ItemsFor(player);
        if (entry is null || entry.X != address.X || entry.Y != address.Y
            || catalog.ByHash(entry.Item.TypeHash)?.Id != address.Base)
            throw new EditError("The hovered item moved or is no longer available.");
        if (tab is null && items.Offered().Any(offered => offered.Id == entry.Id))
            throw new EditError("Take the item off sale before editing it.");
        if (!entry.Item.Components.Contains("Mods"))
            throw new EditError("This item has no native Mods component.");
        return new(Guid.NewGuid(), player, address, tab is null ? null : stash, tab, row, entry);
    }

    async Task Open(IClientSession client, OpenEditor request)
    {
        ItemReply reply;
        try
        {
            var edit = Locate(ActivePlayer(client), request.Address);
            reply = new(request.Request, View(edit));
            sessions[client.ConnectionId] = edit;
        }
        catch (EditError ex) { reply = new(request.Request, Error: ex.Message); }
        await client.SendAsync(EditorProtocol.Id, reply);
    }

    async Task SearchMods(IClientSession client, FindMods request)
    {
        ModReply reply;
        try
        {
            var edit = Session(client, request.Ticket);
            var catalog = Game.ItemsFor(edit.Player);
            var type = TargetBase(edit, request.Draft.Base);
            var draft = request.Draft;
            var mods = catalog.Mods.All.AsEnumerable();
            if (!request.All)
            {
                var existing = edit.Original.Item.Mods.Select(mod => mod.Hash).ToHashSet();
                var used = draft.Mods.Where(mod => mod.OriginalIndex < 0).Select(mod => mod.Id).ToHashSet(StringComparer.Ordinal);
                var families = draft.Mods.Select(mod => catalog.Mods.ById(mod.Id)).OfType<ModCatalog.Mod>()
                    .SelectMany(mod => mod.Families).ToHashSet();
                var pool = Game.RollsFor(edit.Player)
                    .Pool(type, Math.Clamp(draft.Level, 1, 100), (ItemInfluence)draft.Influence & InfluenceMask)
                    .Select(entry => entry.Mod.Id).ToHashSet(StringComparer.Ordinal);
                var implicits = (type.Implicits ?? []).Select(mod => mod.Id).ToHashSet(StringComparer.Ordinal);
                var cluster = type.Cluster;
                mods = mods.Where(mod =>
                    existing.Contains(mod.Hash) ||
                    !used.Contains(mod.Id) && (
                        !draft.Rarity.Equals("Unique", StringComparison.OrdinalIgnoreCase) && pool.Contains(mod.Id) &&
                            !mod.Families.Any(families.Contains) ||
                        implicits.Contains(mod.Id) ||
                        cluster is not null && (mod.Id == cluster.Passives.Id || cluster.Sockets.Values.Any(m => m.Id == mod.Id)) ||
                        mod.GenerationType == 5 && mod.Domain == type.ModDomain && mod.Level <= draft.Level && mod.WeightFor(type.Tags) > 0));
            }
            string query = request.Search.Trim();
            var matches = mods.Where(mod => (Matches(mod.Id, mod.Name, query)
                    || mod.Stats.Any(stat => stat.Name.Contains(query, StringComparison.OrdinalIgnoreCase)))
                && (request.Category == "Any" || Category(mod) == request.Category))
                .OrderBy(mod => mod.Id, StringComparer.OrdinalIgnoreCase)
                .Skip(Math.Clamp(request.Page, 0, 10000) * PageSize).Take(PageSize + 1).ToArray();
            reply = new(request.Request, matches.Take(PageSize).Select(mod => Definition(catalog.Mods, mod)).ToArray(), matches.Length > PageSize);
        }
        catch (EditError ex) { reply = new(request.Request, [], false, ex.Message); }
        await client.SendAsync(EditorProtocol.Id, reply);
    }

    async Task SearchBases(IClientSession client, FindBases request)
    {
        BaseReply reply;
        try
        {
            var edit = Session(client, request.Ticket);
            var catalog = Game.ItemsFor(edit.Player);
            var current = catalog.ByHash(edit.Original.Item.TypeHash)!;
            var matches = catalog.All.Where(type => AllowedBase(edit, current, type) && Matches(type.Id, type.Name, request.Search.Trim()))
                .OrderBy(type => type.Name, StringComparer.OrdinalIgnoreCase).ThenBy(type => type.Id, StringComparer.Ordinal)
                .Skip(Math.Clamp(request.Page, 0, 10000) * PageSize).Take(PageSize + 1).ToArray();
            reply = new(request.Request, matches.Take(PageSize).Select(type => new BaseChoice(type.Id, type.Name)).ToArray(), matches.Length > PageSize);
        }
        catch (EditError ex) { reply = new(request.Request, [], false, ex.Message); }
        await client.SendAsync(EditorProtocol.Id, reply);
    }

    async Task Apply(IClientSession client, ApplyItem request)
    {
        ItemReply reply;
        bool committed = false;
        try
        {
            var edit = Session(client, request.Ticket);
            var player = edit.Player;
            var replacement = Build(edit.Original.Item, Game.ItemsFor(player), TargetBase(edit, request.Draft.Base), request.Draft);
            if (edit.Tab is int restrictedTab && edit.Stash!.TypeOf(restrictedTab).Contains("Unique", StringComparison.OrdinalIgnoreCase)
                && (replacement.Rarity != edit.Original.Item.Rarity || replacement.CustomName != edit.Original.Item.CustomName))
                throw new EditError("Move this item out of the Unique Collection tab to change its name or rarity.");
            var inventory = Game.ItemsOf(player);

            Item Replace(Item current)
            {
                if (!ReferenceEquals(current, edit.Original.Item))
                    throw new EditError("The item changed. Reopen it before applying.");
                context.Lifetime.Stopping.ThrowIfCancellationRequested();
                Backup(edit);
                return replacement;
            }

            var saved = Saves.Atomically(() =>
            {
                var latest = Locate(player, edit.Address);
                if (!ReferenceEquals(latest.Original, edit.Original) || !ReferenceEquals(latest.Stash, edit.Stash) || latest.Tab != edit.Tab)
                    throw new EditError("The item moved or changed. Reopen it before applying.");
                var changed = edit.Tab is int tab ? edit.Stash!.Change(tab, edit.Address.Item, Replace)
                    : inventory.Change(edit.Row, edit.Address.Item, Replace);
                if (changed is not null)
                    Saves.FlushSession(Program.CharacterName(player), player.Character.Account, player.Character.League);
                return changed;
            });
            if (saved is null) throw new EditError("The item was removed before the save.");
            committed = true;
            var address = edit.Address with { Base = request.Draft.Base };
            edit = edit with { Original = saved, Ticket = Guid.NewGuid(), Address = address };
            sessions[client.ConnectionId] = edit;
            if (edit.Tab is int stashTab)
                await Game.SendTabChange(player, edit.Stash!, stashTab, [saved.Id], [saved], "Item editor stash update");
            else
            {
                var packet = InstanceItems.InventoryChange(address.Inventory, inventory.NextRevision(edit.Row), [saved.Id], [saved]);
                await global::Client.For(player).SendPacket(0x00bf, packet.AsMemory(2), "Item editor inventory update");
            }
            reply = new(request.Request, View(edit), Committed: true);
        }
        catch (EditError ex) { reply = new(request.Request, Error: ex.Message, Committed: committed); }
        catch (Exception ex)
        {
            context.Log(ex.ToString());
            reply = new(request.Request, Error: committed
                ? "Saved on the server. Reconnect to refresh the inventory."
                : "The save did not complete. Your draft is still open.", Committed: committed);
        }
        await client.SendAsync(EditorProtocol.Id, reply);
    }

    async Task Preview(IClientSession client, PreviewItem request)
    {
        PreviewReply reply;
        try
        {
            var edit = Session(client, request.Ticket);
            var catalog = Game.ItemsFor(edit.Player);
            var basis = TargetBase(edit, request.Draft.Base);
            var item = Build(edit.Original.Item, catalog, basis, request.Draft);
            var properties = new List<string>();
            var (str, dex, intelligence) = ItemModStats.AttributeRequirements(catalog, item, basis);
            int level = ItemModStats.LevelRequirement(item, basis.DropLevel, catalog.Mods);
            properties.Add($"Requires Lv {level}  Str {str}  Dex {dex}  Int {intelligence}");
            if (catalog.Defences(basis) is { } defence)
            {
                var (armour, evasion, energyShield) = ItemDefences.Calculate(item, defence, catalog.Mods);
                var ward = ItemDefences.Ward(item, defence, catalog.Mods);
                if (armour > 0) properties.Add($"Armour  {armour}");
                if (evasion > 0) properties.Add($"Evasion  {evasion}");
                if (energyShield > 0) properties.Add($"Energy Shield  {energyShield}");
                if (ward > 0) properties.Add($"Ward  {ward}");
            }
            if (catalog.ShieldBlock(basis) > 0) properties.Add($"Block  {ItemModStats.ShieldBlock(catalog, item, basis)}%");
            if (Program.Skills.WeaponBase(basis.Row) is { } weapon)
            {
                var values = ItemWeaponStats.Calculate(item, weapon, catalog.Mods);
                var physical = values.Damage[DamageType.Physical];
                properties.Add($"Physical damage  {physical.Min:g}–{physical.Max:g}");
                if (values.AttackMs > 0) properties.Add($"Attacks per second  {1000d / values.AttackMs:0.00}");
                var local = ItemModStats.Local(item, catalog.Mods);
                int crit = AddedBaseCriticalStrike.LocalWeaponChance(catalog.WeaponCritical(basis),
                    local.GetValueOrDefault(Stat.LocalCriticalStrikeChance), local.GetValueOrDefault(Stat.LocalCriticalStrikeChancePlusPct));
                properties.Add($"Critical strike chance  {crit / 100d:0.00}%");
            }
            reply = new(request.Request, properties.ToArray());
        }
        catch (EditError ex) { reply = new(request.Request, [], ex.Message); }
        await client.SendAsync(EditorProtocol.Id, reply);
    }

    static bool Matches(string id, string name, string query) =>
        id.Contains(query, StringComparison.OrdinalIgnoreCase) || name.Contains(query, StringComparison.OrdinalIgnoreCase);

    static bool AllowedBase(EditSession edit, ItemCatalog.BaseType current, ItemCatalog.BaseType candidate) =>
        current.Hash == candidate.Hash ||
        edit.Tab is null && edit.Original.Item.Rarity != ItemRarity.Unique && !current.Stackable && !candidate.Stackable
        && current.Cluster is null && candidate.Cluster is null && current.Width == candidate.Width && current.Height == candidate.Height
        && current.Class == candidate.Class && candidate.Supported && !candidate.Unmodifiable
        && current.Components.SequenceEqual(candidate.Components);

    static ItemCatalog.BaseType TargetBase(EditSession edit, string id)
    {
        var catalog = Game.ItemsFor(edit.Player);
        var current = catalog.ByHash(edit.Original.Item.TypeHash)!;
        if (id == current.Id) return current;
        var candidate = catalog.Find(id);
        return candidate is not null && candidate.Id == id && AllowedBase(edit, current, candidate) ? candidate
            : throw new EditError("That base cannot safely replace the current base and inventory shape.");
    }

    static string Category(ModCatalog.Mod mod) => mod.GenerationType switch
    {
        1 => "Prefix", 2 => "Suffix", 5 => "Corruption", _ => mod.DefaultSection.ToString(),
    };

    static ModDefinition Definition(ModCatalog catalog, ModCatalog.Mod mod) => new(mod.Id, mod.Name, mod.DefaultSection.ToString(),
        Category(mod), string.Join(", ", mod.Families), mod.Level, mod.Stats.Select((stat, index) =>
        {
            var range = mod.RangeAt(index);
            return new StatSlot(stat.Name, range.Min, range.Max);
        }).ToArray(),
        catalog.ByHash(mod.Hash)?.Id == mod.Id);

    static ItemView View(EditSession edit)
    {
        var item = edit.Original.Item;
        var catalog = Game.ItemsFor(edit.Player);
        var basis = catalog.ByHash(item.TypeHash)!;
        var (str, dex, intelligence) = catalog.Requirements(basis);
        var defence = catalog.Defences(basis);
        var low = defence?.AtRoll(0) ?? default;
        var high = defence?.AtRoll(31) ?? default;
        var mods = item.Mods.Select((mod, index) => new ModValue(index, catalog.Mods.ByHash(mod.Hash)?.Id ?? $"0x{mod.Hash:x4}",
            mod.Section.ToString(), mod.Values.ToArray())).ToArray();
        var draft = new ItemDraft(basis.Id, item.Rarity.ToString(), item.CustomName, item.ItemLevel, item.RequiredLevel, item.Quality, item.DefenceBaseRoll,
            item.Identified, item.Corrupted, item.Mirrored, item.Split, item.Synthesised, (int)item.Influences, SocketText(item), mods);
        return new(edit.Ticket, draft, basis.Name,
            item.CustomName ?? (item.NameWords.Count == 0 ? basis.Name : Game.RollsFor(edit.Player).NameOf(item.NameWords)),
            $"Lv {basis.DropLevel}  Str {str}  Dex {dex}  Int {intelligence}",
            [low.Armour, low.Evasion, low.EnergyShield], [high.Armour, high.Evasion, high.EnergyShield],
            item.Mods.Select(mod => catalog.Mods.ByHash(mod.Hash)).OfType<ModCatalog.Mod>().DistinctBy(mod => mod.Id)
                .Select(mod => Definition(catalog.Mods, mod)).ToArray(),
            basis.Components.Contains("Quality") || item.AlternateQualityType is not null,
            basis.Components.Contains("Armour"), basis.Components.Contains("Sockets"));
    }

    internal static Item Build(Item original, ItemCatalog catalog, ItemCatalog.BaseType basis, ItemDraft draft)
    {
        if (!Enum.TryParse<ItemRarity>(draft.Rarity, out var rarity) || !Enum.IsDefined(rarity)
            || rarity == ItemRarity.Unique && original.Rarity != ItemRarity.Unique && string.IsNullOrWhiteSpace(draft.CustomName))
            throw new EditError("Choose a valid rarity. A new Unique needs a custom name.");
        if (draft.Level is < 1 or > 100 && draft.Level != original.ItemLevel)
            throw new EditError("Item level must be 1–100.");
        if (draft.RequiredLevel is < 0 or > 255)
            throw new EditError("Required level must be 0–255 or blank for automatic.");
        if (draft.Quality is < 0 or > 255 || draft.Quality != original.Quality && original.AlternateQualityType is null
            && !basis.Components.Contains("Quality"))
            throw new EditError("This item cannot store that quality.");
        if (draft.DefenceRoll is < 0 or > Item.SpecialDefenceBaseRoll
            || draft.DefenceRoll != original.DefenceBaseRoll && !basis.Components.Contains("Armour"))
            throw new EditError("The defence roll must be 0–32 and requires an Armour component.");
        if ((draft.Influence & ~(int)InfluenceMask) != 0 || draft.CustomName is { Length: > 128 })
            throw new EditError("Invalid influences or a name longer than 128 characters.");
        if (draft.Mods.Length > 5 * byte.MaxValue)
            throw new EditError("The item has too many modifiers.");

        var mods = new List<ItemMod>(draft.Mods.Length);
        var preservedFractured = original.Mods.Select((mod, i) => (mod, i)).Where(entry => entry.mod.Section == ModSection.Explicit)
            .Take(original.FracturedCount).Select(entry => entry.i).ToArray();
        bool ordinaryChanged = false;
        int fractured = 0;
        var usedOriginal = new HashSet<int>();
        foreach (var entry in draft.Mods)
        {
            if (!Enum.TryParse<ModSection>(entry.Section, out var section) || !Enum.IsDefined(section))
                throw new EditError($"Unknown section for {entry.Id}.");
            var mod = catalog.Mods.ById(entry.Id);
            ItemMod? previous = entry.OriginalIndex >= 0 && entry.OriginalIndex < original.Mods.Count
                && usedOriginal.Add(entry.OriginalIndex) ? original.Mods[entry.OriginalIndex] : null;
            if (previous is not null && previous.Section == section && previous.Values.SequenceEqual(entry.Values)
                && (mod?.Hash == previous.Hash || mod is null && entry.Id == $"0x{previous.Hash:x4}"))
                mods.Add(previous);
            else
            {
                if (mod is null || catalog.Mods.ByHash(mod.Hash)?.Id != mod.Id)
                    throw new EditError($"{entry.Id} has no unambiguous wire ID in Mods.dat.");
                if (entry.Values.Length != mod.Stats.Count)
                    throw new EditError($"{entry.Id} needs {mod.Stats.Count} stat values.");
                if (!draft.Identified && section == ModSection.Explicit)
                    throw new EditError("Identify the item before editing explicit modifiers.");
                mods.Add(new(section, mod.Hash, entry.Values));
            }
            bool wasFractured = previous is not null && preservedFractured.Contains(entry.OriginalIndex);
            if (wasFractured && (ordinaryChanged || section != ModSection.Explicit))
                throw new EditError("Fractured modifiers must stay at the start of the Explicit list.");
            if (section == ModSection.Explicit)
            {
                if (wasFractured) fractured++;
                else ordinaryChanged = true;
            }
        }
        if (mods.GroupBy(mod => mod.Section).Any(section => section.Count() > byte.MaxValue))
            throw new EditError("The native protocol stores at most 255 modifiers per section.");

        var result = original with
        {
            TypeHash = basis.Hash,
            VisualIdentity = basis.Hash == original.TypeHash ? original.VisualIdentity : basis.VisualIdentity,
            Rarity = rarity, ItemLevel = (byte)draft.Level, Quality = (byte)draft.Quality,
            DefenceBaseRoll = (byte)draft.DefenceRoll, CustomName = draft.CustomName,
            Identified = draft.Identified, Corrupted = draft.Corrupted, Mirrored = draft.Mirrored,
            Split = draft.Split, Synthesised = draft.Synthesised, Influences = (ItemInfluence)draft.Influence,
            Mods = mods, FracturedCount = (byte)fractured,
        };
        if (draft.Sockets != SocketText(original)) result = EditSockets(result, basis, draft.Sockets);
        result = result with { RequiredLevel = draft.RequiredLevel };
        if (basis.Hash != original.TypeHash && result.Sockets.Count > CurrencyEffects.SocketCapacity(result, basis))
            throw new EditError("The new base cannot hold the current socket layout.");
        if (Item.ExtraModsOf?.Invoke(result) is { Count: > 0 } extra
            && mods.Concat(extra).GroupBy(mod => mod.Section).Any(section => section.Count() > byte.MaxValue))
            throw new EditError("Active mods would overflow the native modifier list.");
        _ = result.Payload();
        return result;
    }

    static string SocketText(Item item)
    {
        var colours = item.Sockets.Select(socket => (byte)socket.Colour).ToArray();
        int offset = 0;
        return string.Join(" ", (item.Links ?? Enumerable.Repeat((byte)1, colours.Length).ToArray())
            .Select(count =>
            {
                string group = string.Join("-", colours.Skip(offset).Take(count));
                offset += count;
                return group;
            }));
    }

    static Item EditSockets(Item item, ItemCatalog.BaseType basis, string layout)
    {
        if (!basis.Components.Contains("Sockets")) throw new EditError("This item has no Sockets component.");
        var groups = layout.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var colours = groups.SelectMany(group => group.Split('-')).ToArray();
        if (colours.Length > Math.Min(6, CurrencyEffects.SocketCapacity(item, basis)))
            throw new EditError("Too many sockets for this native component.");
        var sockets = new List<ItemSocket>(colours.Length);
        for (int i = 0; i < colours.Length; i++)
        {
            if (!byte.TryParse(colours[i], out byte raw) || !Enum.IsDefined((SocketColour)raw))
                throw new EditError("Socket colours are 1 red, 2 green, 3 blue, 4 white, 5 Abyss, 6 Delve.");
            var gem = i < item.Sockets.Count ? item.Sockets[i].Gem : null;
            if (gem is not null && raw != (byte)item.Sockets[i].Colour)
                throw new EditError("Remove the socketed gem before changing its socket colour.");
            sockets.Add(new((SocketColour)raw, gem));
        }
        if (item.Sockets.Skip(sockets.Count).Any(socket => socket.Gem is not null))
            throw new EditError("Remove the socketed gem before deleting its socket.");
        return item with { Sockets = sockets, Links = groups.Select(group => (byte)(group.Count(c => c == '-') + 1)).ToArray() };
    }

    static void Backup(EditSession edit)
    {
        var folder = Path.GetFullPath(Path.Combine("data", "mods", EditorProtocol.Id, "backups"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json");
        var buffer = JsonSerializer.SerializeToUtf8Bytes(new { edit.Address, edit.Original });
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(buffer);
        stream.Flush(flushToDisk: true);
    }
}
