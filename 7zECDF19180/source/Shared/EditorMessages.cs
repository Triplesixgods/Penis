namespace UniversalItemEditor;

public static class EditorProtocol
{
    public const string Id = "universal-item-editor";
    public const string Layout = "Metadata/UI/Mods/UniversalItemEditor.ui";
}

public sealed record ItemAddress(uint Inventory, uint Item, int X, int Y, string Base);
public sealed record OpenEditor(int Request, ItemAddress Address);
public sealed record FindMods(int Request, Guid Ticket, string Search, string Category, bool All, int Page, ItemDraft Draft);
public sealed record FindBases(int Request, Guid Ticket, string Search, int Page);
public sealed record PreviewItem(int Request, Guid Ticket, ItemDraft Draft);
public sealed record ApplyItem(int Request, Guid Ticket, ItemDraft Draft);
public sealed record ModValue(int OriginalIndex, string Id, string Section, int[] Values);
public sealed record StatSlot(string Name, int Min, int Max);
public sealed record ModDefinition(string Id, string Name, string Section, string Category, string Groups, int Level,
    StatSlot[] Stats, bool Encodable);
public sealed record BaseChoice(string Id, string Name);
public sealed record ItemDraft(string Base, string Rarity, string? CustomName, int Level, int? RequiredLevel, int Quality, int DefenceRoll,
    bool Identified, bool Corrupted, bool Mirrored, bool Split, bool Synthesised, int Influence, string Sockets, ModValue[] Mods);
public sealed record ItemView(Guid Ticket, ItemDraft Draft, string BaseName, string Name, string Requirements,
    int[] MinDefences, int[] MaxDefences, ModDefinition[] Definitions, bool HasQuality, bool HasArmour, bool HasSockets);
public sealed record ItemReply(int Request, ItemView? Item = null, string? Error = null, bool Committed = false);
public sealed record ModReply(int Request, ModDefinition[] Matches, bool HasMore, string? Error = null);
public sealed record BaseReply(int Request, BaseChoice[] Matches, bool HasMore, string? Error = null);
public sealed record PreviewReply(int Request, string[] Properties, string? Error = null);
