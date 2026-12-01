using System.Text.Json;
using GameServer.Core;
using GameServer.Core.Protocol.Instance;
using LocalExile.Client.Sdk;
using LocalExile.Client.Waypoint;
using UniversalItemEditor;

if (args.Length != 1) throw new ArgumentException("Pass the UniversalItemEditor source folder.");
var layout = Path.Combine(args[0], "Client/Metadata/UI/Mods/UniversalItemEditor.ui");
var diagnostics = UiLayoutLinter.Lint(File.ReadAllText(layout), layout);
Check(diagnostics.Count == 0, "native layout lints: " + string.Join(", ", diagnostics));
var clientManifest = ClientModManifest.LoadFromFile(Path.Combine(args[0], "mod.json"));
Check(clientManifest.Id == EditorProtocol.Id && clientManifest.Assembly == EditorProtocol.Id + ".Client.dll",
    "native manifest resolves the client assembly");

var stats = ClientTable.FromRows("Stats",
[
    new Dictionary<string, object?> { ["Id"] = "test_damage", ["IsLocal"] = true },
    new Dictionary<string, object?> { ["Id"] = "test_life", ["IsLocal"] = false },
]);

Dictionary<string, object?> Row(string id, int hash, int key, int domain = 1) => new()
{
    ["Id"] = id, ["HASH16"] = hash, ["Name"] = id, ["Domain"] = domain, ["GenerationType"] = 1,
    ["Level"] = 25, ["StatsKey1"] = key, ["Stat1Min"] = 5, ["Stat1Max"] = 10,
    ["IsEssenceOnlyModifier"] = false,
};

using var tables = ClientTables.Use(stats, ClientTable.FromRows("Mods",
[
    Row("WeaponOnly", 111, 0), Row("Existing", 222, 1), Row("SharedHash", 111, 1, 4), Row("OtherDomain", 333, 1, 4),
]));
var catalog = new ItemCatalog("data");
var baseType = new ItemCatalog.BaseType(8000, "Metadata/Items/Test/SyntheticArmour", "Synthetic Armour",
    905002, 2, 3, 10, ["Base", "Mods", "Armour", "Quality"], 0, "Body Armour", DropLevel: 42);
using var overlay = ItemCatalog.RegisterOverlay("uie-smoke", baseType);
var initial = ItemCatalog.Create(baseType) with
{
    Rarity = ItemRarity.Unique, NameWords = [42], VisualIdentity = 44, ItemLevel = 85, Quality = 20,
    CustomName = "Synthetic Watcher", Corrupted = true, Foulborn = true, Note = "keep me", MemoryStrands = 2,
    ContentData = new Dictionary<string, string> { ["payload"] = "kept" },
    Mods = [new(ModSection.Explicit, 222, [8])],
};
var draft = new ItemDraft(baseType.Id, "Unique", initial.CustomName, 100, 91, 24, 31, true, true, false, false, false, 32, "",
[
    new(0, "Existing", "Explicit", [57]),
    new(-1, "WeaponOnly", "Explicit", [int.MaxValue]),
    new(-1, "OtherDomain", "Implicit", [int.MinValue]),
    new(-1, "WeaponOnly", "Enchant", [1000]),
]);

var edited = EditorServer.Build(initial, catalog, baseType, draft);
Check(initial.Mods.Count == 1 && initial.Mods[0].Values[0] == 8, "draft leaves source untouched");
Check(edited.Rarity == ItemRarity.Unique && edited.CustomName == initial.CustomName
    && edited.NameWords.SequenceEqual(initial.NameWords) && edited.VisualIdentity == 44 && edited.TypeHash == initial.TypeHash,
    "unique identity stays intact");
Check(edited.Foulborn && edited.Note == "keep me" && edited.ContentData?["payload"] == "kept" && edited.MemoryStrands == 2,
    "untouched data stays intact");
Check(edited.Mods.SelectMany(mod => mod.Values).SequenceEqual([57, int.MaxValue, int.MinValue, 1000])
    && edited.Mods.Select(mod => mod.Hash).SequenceEqual<ushort>([222, 111, 333, 111]),
    "existing value, three arbitrary additions, cross-domain, duplicate, signed values");
Check(edited.ItemLevel == 100 && edited.RequiredLevel == 91 && edited.Quality == 24 && edited.DefenceBaseRoll == 31,
    "levels, required-level override, quality and defence roll");
Check(edited.Payload().Length > 0, "stock item serializer encodes edited record");

foreach (string rarity in new[] { "Normal", "Rare" })
{
    var before = initial with { Rarity = Enum.Parse<ItemRarity>(rarity), CustomName = null };
    var after = EditorServer.Build(before, catalog, baseType, draft with { Rarity = rarity, CustomName = null });
    Check(after.Rarity == before.Rarity && after.Mods.Count == 4, $"{rarity} item edit");
}

Reject(draft with { Level = 101 });
Reject(draft with { DefenceRoll = 33 });
Reject(draft with { Mods = [new(-1, "SharedHash", "Explicit", [1])] });
Reject(draft with { Mods = [new(-1, "WeaponOnly", "Explicit", [1, 2])] });
Reject(draft with { Mods = [new(-1, "WeaponOnly", "Unknown", [1])] });
Reject(draft with { Identified = false });
Reject(draft with { Mods = [.. Enumerable.Repeat(new ModValue(-1, "WeaponOnly", "Explicit", [1]), 256)] });

var path = Path.Combine(Path.GetTempPath(), "uie-test-" + Guid.NewGuid().ToString("N"), "saves.db");
Saves.Open(path);
string character = "EditorSmoke";
const byte row = PlayerInventories.MainInventory;
const uint id = 16;
CharacterSaves.SetInventories(character, new() { [row] = [new(id, 1, 2, CharacterSaves.ToSaved(initial, catalog.Mods))] });
var inventory = PlayerInventories.For(character, catalog);
var remembered = inventory.Items(row).Single();
var replacement = EditorServer.Build(remembered.Item, catalog, baseType, draft);
Saves.PinSession(character, null, null);
var saved = Saves.Atomically(() =>
{
    var replaced = inventory.Change(row, id, item =>
        ReferenceEquals(item, remembered.Item) ? replacement : throw new InvalidOperationException("stale"));
    Saves.FlushSession(character, null, null);
    return replaced!;
});
Check(saved.Id == id && saved.X == 1 && saved.Y == 2 && inventory.Items(row).Count == 1, "same inventory ID and cell, no copies");
PlayerInventories.Forget(character);
Saves.Open(path);
inventory = PlayerInventories.For(character, catalog);
var reloaded = inventory.Items(row).Single();
Check(reloaded.Id == id && reloaded.Item.ItemLevel == 100, $"pin, commit, flush and reload item level (got {reloaded.Item.ItemLevel})");
Check(reloaded.Item.RequiredLevel == 91, $"required level survives reload (got {reloaded.Item.RequiredLevel})");
Check(reloaded.Item.ContentData?["payload"] == "kept", "content data survives reload");
Check(reloaded.Item.Payload().SequenceEqual(replacement.Payload()), "wire data survives reload");
try
{
    inventory.Change(row, id, item =>
        ReferenceEquals(item, remembered.Item) ? replacement : throw new InvalidOperationException("stale"));
    throw new Exception("Stale reference was accepted.");
}
catch (InvalidOperationException ex) when (ex.Message == "stale")
{
    Check(ReferenceEquals(inventory.Items(row).Single(), reloaded), "stale original cannot overwrite the current record");
}
var removed = inventory.Remove(row, id);
Check(removed is not null && inventory.Change(row, id, _ => edited) is null && inventory.Items(row).Count == 0,
    "removed item cannot be resurrected by a replacement");

var copy = JsonSerializer.Deserialize<ItemDraft>(JsonSerializer.Serialize(draft));
Check(copy?.Mods[2].Values[0] == int.MinValue, "typed draft message preserves signed integers");
Console.WriteLine("All smoke tests passed.");

void Reject(ItemDraft invalid)
{
    try { EditorServer.Build(initial, catalog, baseType, invalid); }
    catch (Exception ex) when (ex.GetType().Name == "EditError")
    {
        Console.WriteLine("PASS invalid draft rejected: " + ex.Message);
        return;
    }
    throw new InvalidOperationException("Invalid draft was accepted.");
}

static void Check(bool success, string scenario)
{
    if (!success) throw new InvalidOperationException(scenario);
    Console.WriteLine("PASS " + scenario);
}
