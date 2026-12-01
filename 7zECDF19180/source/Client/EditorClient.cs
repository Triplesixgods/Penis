using System.Globalization;
using System.Text.Json;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;

namespace UniversalItemEditor;

public sealed class EditorClient : IClientMod
{
    const string DefaultChord = "Ctrl+Alt+I";
    static readonly string[] Categories = ["Any", "Prefix", "Suffix", "Implicit", "Corruption", "Enchant"];
    static readonly string[] Sections = ["Implicit", "Explicit", "Enchant", "Scourge", "Hidden"];
    static readonly string[] Rarities = ["Normal", "Magic", "Rare", "Unique"];
    readonly List<IDisposable> registrations = [];
    readonly Stack<ItemDraft> undo = new();
    readonly Stack<ItemDraft> redo = new();
    readonly Dictionary<string, ModDefinition> definitions = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> baseNames = new(StringComparer.Ordinal);
    IClientContext? context;
    IUiWindow? window;
    ItemView? original;
    ItemDraft? draft;
    ILabel status = null!, listHeader = null!, modHeading = null!, title = null!;
    ITextBox search = null!, name = null!, level = null!, requiredLevel = null!, quality = null!, defence = null!, sockets = null!;
    IComboBox category = null!, rarity = null!, section = null!;
    IListBox searchList = null!, mods = null!;
    IScrollableFrame preview = null!;
    ICheckBox all = null!, identified = null!, corrupted = null!, mirrored = null!, split = null!, synthesised = null!;
    readonly ICheckBox[] influences = new ICheckBox[6];
    readonly ILabel[] statNames = new ILabel[8];
    readonly ITextBox[] statValues = new ITextBox[8];
    ModDefinition[] results = [];
    BaseChoice[] bases = [];
    int sequence, itemRequest, listRequest, previewRequest, page, selected = -1;
    bool applying, baseMode, more, rendering;
    string[] effectiveProperties = [];
    IGameServices Game => context!.Game;

    public void Load(IClientContext client)
    {
        context = client;
        var chord = KeyChord.TryParse(ReadChord(client), out var configured)
            ? configured : KeyChord.FromKey('I', KeyModifiers.Control | KeyModifiers.Alt);
        registrations.Add(Game.Input.Keybinds.Register(EditorProtocol.Id + ".open", "Universal Item Editor", chord, Toggle,
            allowWhenTextInputFocused: false, suppressGameInput: true));
        foreach (var conflict in Game.Input.Keybinds.Conflicts.Where(conflict =>
            conflict.KeybindId == EditorProtocol.Id + ".open" || conflict.ConflictingKeybindId == EditorProtocol.Id + ".open"))
            client.Logger.Info(conflict.Message);
        registrations.Add(client.Net.On<ItemReply>(reply => Dispatch(() => ReceiveItem(reply))));
        registrations.Add(client.Net.On<ModReply>(reply => Dispatch(() => ReceiveMods(reply))));
        registrations.Add(client.Net.On<BaseReply>(reply => Dispatch(() => ReceiveBases(reply))));
        registrations.Add(client.Net.On<PreviewReply>(reply => Dispatch(() => ReceivePreview(reply))));
        Game.Lifecycle.Disconnected += Disconnected;
    }

    public void Unload()
    {
        if (context is not null) Game.Lifecycle.Disconnected -= Disconnected;
        foreach (var registration in registrations) registration.Dispose();
        registrations.Clear();
        Close();
        context = null;
    }

    static string ReadChord(IClientContext client)
    {
        var file = Path.Combine(client.ModDirectory, "hotkey.json");
        try
        {
            if (!File.Exists(file)) File.WriteAllText(file, JsonSerializer.Serialize(DefaultChord));
            return JsonSerializer.Deserialize<string>(File.ReadAllText(file)) ?? DefaultChord;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            client.Logger.Info($"Item editor hotkey: {ex.Message}");
            return DefaultChord;
        }
    }

    void Dispatch(Action action)
    {
        var scheduler = context?.Scheduler;
        if (scheduler?.IsOnGameThread == true) action();
        else scheduler?.RunOnGameThread(() => { if (context is not null) action(); });
    }

    void Disconnected(string? _) => Dispatch(Close);

    void Toggle()
    {
        if (window is { IsOpen: true })
        {
            if (!applying) Close();
            return;
        }
        if (itemRequest != 0) { itemRequest = 0; return; }
        if (Game.Hover.RefreshCursorItem() is { Mode: not CursorMode.Empty })
        {
            Toast("Put down the held item or cancel currency use first.");
            return;
        }
        if (Game.Hover.RefreshHoveredItem() is not { ItemId: > 0, InventoryId: > 0 } item)
        {
            Toast("Hover over a backpack or personal stash item.");
            return;
        }
        itemRequest = ++sequence;
        if (!Send(new OpenEditor(itemRequest, new(item.InventoryId, item.ItemId, item.GridX, item.GridY, item.MetadataPath))))
            itemRequest = 0;
        else _ = ExpireRequest(itemRequest);
    }

    bool Send<T>(T message)
    {
        try { context!.Net.Send(message); return true; }
        catch (Exception ex)
        {
            context?.Logger.Info(ex.Message);
            Toast("Could not send the editor request. Check the LocalExile connection.");
            return false;
        }
    }

    async Task ExpireRequest(int request)
    {
        await Task.Delay(TimeSpan.FromSeconds(10));
        Dispatch(() =>
        {
            if (request != itemRequest) return;
            itemRequest = 0;
            bool wasApplying = applying;
            applying = false;
            string message = wasApplying
                ? "No save acknowledgement. Reopen the item to check the server state."
                : "No reply. Check that the server mod is enabled.";
            if (window is { IsOpen: true }) status.Text = message;
            Toast(message);
        });
    }

    void Toast(string message, ToastSeverity severity = ToastSeverity.Warning) =>
        Game.Toasts.Show("Universal Item Editor", message, severity);

    void Close()
    {
        var current = window;
        window = null;
        current?.Dispose();
        original = null;
        draft = null;
        definitions.Clear();
        baseNames.Clear();
        undo.Clear();
        redo.Clear();
        selected = -1;
        previewRows = null;
        effectiveProperties = [];
        previewRequest = 0;
        itemRequest = 0;
        listRequest = 0;
        applying = false;
    }

    void ReceiveItem(ItemReply reply)
    {
        if (reply.Request != itemRequest) return;
        itemRequest = 0;
        applying = false;
        if (reply.Item is not { } item)
        {
            var message = reply.Error ?? "The item is unavailable.";
            if (window is { IsOpen: true }) status.Text = message;
            Toast(message);
            return;
        }
        original = item;
        draft = item.Draft;
        definitions.Clear();
        foreach (var definition in item.Definitions) definitions[definition.Id] = definition;
        baseNames[item.Draft.Base] = item.BaseName;
        undo.Clear();
        redo.Clear();
        selected = -1;
        if (window is not { IsOpen: true }) BuildWindow();
        RefreshDraft();
        status.Text = reply.Committed ? "Changes saved." : "Changes are saved when you select Apply.";
        if (reply.Committed) Toast("Changes saved.", ToastSeverity.Success);
        Query(0);
    }

    void BuildWindow()
    {
        window = Game.Ui.Load(EditorProtocol.Layout, "universal_item_editor");
        window.Closed += Close;
        title = Label(window, "Universal Item Editor", 20, 12, 800);
        Button(window, "Cancel", 1010, 10, 95, CloseIfIdle);
        status = Label(window, "", 20, 630, 940);
        var catalog = Frame(window, 20, 53, 326, 530);
        var fields = Frame(window, 367, 53, 416, 563);
        var tooltip = Frame(window, 805, 53, 300, 555);

        listHeader = Label(catalog, "Modifier catalog", 0, 0, 225);
        Button(catalog, "Mods / Bases", 221, 0, 103, () => { baseMode = !baseMode; Query(0); });
        search = Text(catalog, 0, 38, 222, 120);
        search.Submitted += _ => Query(0);
        Button(catalog, "Search", 230, 38, 94, () => Query(0));
        all = Check(catalog, "All Mods (Unrestricted)", 0, 76, 195);
        all.CheckedChanged += _ => Query(0);
        category = Combo(catalog, Categories, 203, 72, 121);
        category.SelectionChanged += _ => Query(0);
        searchList = Place(Game.Ui.CreateListBox(catalog), 0, 109, 324, 336);
        searchList.SelectionChanged += index =>
        {
            if (!baseMode && index >= 0 && index < results.Length)
            {
                var mod = results[index];
                status.Text = $"{mod.Id} | {mod.Category} | Lv {mod.Level} | Groups {mod.Groups}";
            }
        };
        Button(catalog, "Previous", 0, 463, 83, () => { if (page > 0) Query(page - 1); });
        Button(catalog, "Next", 91, 463, 83, () => { if (more) Query(page + 1); });
        Button(catalog, "Use selected", 186, 463, 138, () => UseSelection(replace: false));
        Button(catalog, "Replace current modifier", 0, 498, 184, () => UseSelection(replace: true));

        Label(fields, "Item properties", 0, 0, 208);
        name = Field(fields, "Custom name", 0, 32, 404, 128);
        rarity = Combo(fields, Rarities, 0, 87, 86);
        level = Field(fields, "Item level", 94, 69, 65, 3);
        requiredLevel = Field(fields, "Req. level", 167, 69, 68, 3);
        quality = Field(fields, "Quality", 243, 69, 65, 3);
        defence = Field(fields, "Defence roll", 316, 69, 88, 2);
        identified = Check(fields, "Identified", 0, 117, 91);
        corrupted = Check(fields, "Corrupted", 96, 117, 91);
        mirrored = Check(fields, "Mirrored", 192, 117, 86);
        split = Check(fields, "Split", 282, 117, 52);
        synthesised = Check(fields, "Synth", 342, 117, 65);
        string[] labels = ["Shaper", "Elder", "Crusader", "Redeemer", "Hunter", "Warlord"];
        for (int i = 0; i < labels.Length; i++)
            influences[i] = Check(fields, labels[i], i * 135 % 405, 146 + i / 3 * 24, 132);
        sockets = Field(fields, "Sockets (1–6, hyphen links, space groups)", 0, 192, 404, 20);
        foreach (var field in new[] { name, level, requiredLevel, quality, defence, sockets }) field.TextChanged += _ => ReadFields();
        foreach (var flag in new[] { identified, corrupted, mirrored, split, synthesised }.Concat(influences))
            flag.CheckedChanged += _ => ReadFields();
        rarity.SelectionChanged += _ => ReadFields();

        Label(fields, "Item modifiers", 0, 244, 200);
        mods = Place(Game.Ui.CreateListBox(fields), 0, 267, 405, 112);
        mods.SelectionChanged += index => { if (!rendering) { selected = index; RefreshModifier(); } };
        Button(fields, "Remove", 0, 386, 79, Remove);
        Button(fields, "Duplicate", 85, 386, 90, Duplicate);
        Button(fields, "Up", 182, 386, 54, () => Move(-1));
        Button(fields, "Down", 242, 386, 60, () => Move(1));
        section = Combo(fields, Sections, 309, 386, 96);
        section.SelectionChanged += index =>
        {
            if (!rendering && CurrentMod() is { } mod && index >= 0 && index < Sections.Length)
                ReplaceMod(mod with { Section = Sections[index] }, refreshList: true);
        };
        modHeading = Label(fields, "", 0, 418, 407);
        for (int i = 0; i < statValues.Length; i++)
        {
            int index = i;
            float x = i / 4 * 204;
            float y = 444 + i % 4 * 28;
            statNames[i] = Label(fields, "", x, y, 132);
            statValues[i] = Text(fields, x + 135, y, 64, 11);
            statValues[i].TextChanged += value => EditValue(index, value);
        }

        Label(tooltip, "Item preview", 0, 0, 298);
        preview = Place(Game.Ui.CreateScrollableFrame(tooltip), 0, 32, 295, 520);
        Button(window, "Undo", 20, 585, 88, () => Traverse(undo, redo));
        Button(window, "Redo", 116, 585, 88, () => Traverse(redo, undo));
        Button(window, "Reset", 212, 585, 88, () => { if (original is { } item) Update(item.Draft, full: true); });
        Button(window, "Apply", 998, 625, 107, Apply);
        baseMode = false;
    }

    T Place<T>(T control, float x, float y, float width, float height) where T : IUiControl
    {
        control.SetPosition(x, y);
        control.SetSize(width, height);
        control.Visible = true;
        return control;
    }

    IUiControl Frame(IUiControl parent, float x, float y, float w, float h) =>
        Place(Game.Ui.CreateFrame(parent), x, y, w, h);

    ILabel Label(IUiControl parent, string value, float x, float y, float w) =>
        Place(Game.Ui.CreateLabel(parent, value), x, y, w, 23);

    void Button(IUiControl parent, string value, float x, float y, float w, Action clicked) =>
        Place(Game.Ui.CreateButton(parent, value), x, y, w, 27).Clicked += clicked;

    ITextBox Text(IUiControl parent, float x, float y, float w, int max)
    {
        var box = Place((ITextBox)Game.Ui.CreateControl(parent, UiControlKind.TextBox), x, y, w, 25);
        box.MaxLength = max;
        return box;
    }

    ITextBox Field(IUiControl parent, string label, float x, float y, float w, int max)
    {
        Label(parent, label, x, y, w);
        return Text(parent, x, y + 20, w, max);
    }

    ICheckBox Check(IUiControl parent, string label, float x, float y, float w)
    {
        var check = Place((ICheckBox)Game.Ui.CreateControl(parent, UiControlKind.CheckBox), x, y, 22, 23);
        Label(parent, label, x + 23, y, w - 23);
        return check;
    }

    IComboBox Combo(IUiControl parent, string[] options, float x, float y, float w)
    {
        var combo = Place(Game.Ui.CreateComboBox(parent), x, y, w, 27);
        foreach (var option in options) combo.AddItem(option);
        combo.SelectedIndex = 0;
        return combo;
    }

    void CloseIfIdle() { if (!applying) Close(); }

    void Query(int newPage)
    {
        if (original is null || draft is null || window is null) return;
        page = newPage;
        more = false;
        results = [];
        bases = [];
        searchList.ClearItems();
        all.IsEnabled = category.IsEnabled = !baseMode;
        string mode = baseMode ? "Base types" : all.IsChecked ? "All Mods" : "Compatible Mods";
        listHeader.Text = $"{mode}  /  {page + 1}";
        listRequest = ++sequence;
        if (baseMode) Send(new FindBases(listRequest, original.Ticket, search.Text, page));
        else Send(new FindMods(listRequest, original.Ticket, search.Text,
            Categories[Math.Clamp(category.SelectedIndex, 0, Categories.Length - 1)], all.IsChecked, page, draft));
    }

    void ReceiveMods(ModReply reply)
    {
        if (reply.Request != listRequest || baseMode || window is null) return;
        results = reply.Matches;
        more = reply.HasMore;
        foreach (var mod in results)
        {
            definitions[mod.Id] = mod;
            AddRow(searchList, $"{Display(mod)} [{mod.Category}]");
        }
        if (reply.Error is { } error) status.Text = error;
    }

    void ReceiveBases(BaseReply reply)
    {
        if (reply.Request != listRequest || !baseMode || window is null) return;
        bases = reply.Matches;
        more = reply.HasMore;
        foreach (var basis in bases)
        {
            baseNames[basis.Id] = basis.Name;
            AddRow(searchList, basis.Name);
        }
        if (reply.Error is { } error) status.Text = error;
    }

    static string Display(ModDefinition mod) => string.IsNullOrEmpty(mod.Name) ? mod.Id : mod.Name;

    void AddRow(IListBox list, string value)
    {
        var row = Label(list, value, 0, 0, Math.Max(40, list.Rect.Width - 22));
        list.AddItem(row);
    }

    void UseSelection(bool replace)
    {
        if (draft is not { } current || applying || searchList.SelectedIndex < 0) return;
        int index = searchList.SelectedIndex;
        if (baseMode)
        {
            if (!replace && index < bases.Length) Update(current with { Base = bases[index].Id }, full: true);
            return;
        }
        if (index >= results.Length) return;
        var mod = results[index];
        if (!mod.Encodable)
        {
            status.Text = $"{mod.Id} shares a native ID and cannot be serialized.";
            return;
        }
        var values = mod.Stats.Select(stat => stat.Min).ToArray();
        if (replace)
        {
            if (CurrentMod() is { } target) ReplaceMod(target with { Id = mod.Id, Values = values }, refreshList: true);
            else status.Text = "Select the modifier to replace in the center panel.";
        }
        else
        {
            selected = current.Mods.Length;
            Update(current with { Mods = [.. current.Mods, new(-1, mod.Id, mod.Section, values)] }, full: true);
        }
    }

    void ReadFields()
    {
        if (rendering || applying || original is null || draft is not { } current
            || !ValidFields(out int ilvl, out int? required, out int q, out int roll)) return;
        int influence = 0;
        for (int i = 0; i < influences.Length; i++)
            if (influences[i].IsChecked) influence |= 1 << i;
        int rarityIndex = Math.Clamp(rarity.SelectedIndex, 0, Rarities.Length - 1);
        Update(current with
        {
            Rarity = Rarities[rarityIndex], CustomName = name.Text.Length == 0 ? null : name.Text,
            Level = ilvl, RequiredLevel = required, Quality = q, DefenceRoll = roll, Sockets = sockets.Text,
            Identified = identified.IsChecked, Corrupted = corrupted.IsChecked, Mirrored = mirrored.IsChecked,
            Split = split.IsChecked, Synthesised = synthesised.IsChecked, Influence = influence,
        });
    }

    bool ValidFields(out int ilvl, out int? required, out int q, out int roll)
    {
        bool levelOk = Parse(level.Text, out ilvl) && (ilvl is >= 1 and <= 100 || ilvl == original!.Draft.Level);
        bool qualityOk = Parse(quality.Text, out q) && q is >= 0 and <= 255;
        bool defenceOk = Parse(defence.Text, out roll) && roll is >= 0 and <= 32;
        bool requiredOk = Parse(requiredLevel.Text, out int value) && value is >= 0 and <= 255;
        required = requiredOk ? value : null;
        return levelOk && qualityOk && defenceOk && (string.IsNullOrWhiteSpace(requiredLevel.Text) || requiredOk);
    }

    static bool Parse(string value, out int result) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out result);

    void EditValue(int index, string value)
    {
        if (rendering || applying || CurrentMod() is not { } mod || index >= mod.Values.Length) return;
        if (!Parse(value, out var number))
        {
            status.Text = "Enter a signed 32-bit integer.";
            return;
        }
        if (number == mod.Values[index]) return;
        int[] values = [.. mod.Values];
        values[index] = number;
        ReplaceMod(mod with { Values = values }, refreshList: false);
    }

    ModValue? CurrentMod() => draft is { } current && selected >= 0 && selected < current.Mods.Length ? current.Mods[selected] : null;

    void ReplaceMod(ModValue mod, bool refreshList)
    {
        if (draft is not { } current) return;
        var values = (ModValue[])current.Mods.Clone();
        values[selected] = mod;
        Update(current with { Mods = values }, full: refreshList);
    }

    void Remove()
    {
        if (draft is not { } current || CurrentMod() is null || applying) return;
        Update(current with { Mods = current.Mods.Where((_, i) => i != selected).ToArray() }, full: true);
    }

    void Duplicate()
    {
        if (draft is not { } current || CurrentMod() is not { } mod || applying) return;
        if (!definitions.TryGetValue(mod.Id, out var definition) || !definition.Encodable)
        {
            status.Text = "This modifier cannot be duplicated.";
            return;
        }
        selected = current.Mods.Length;
        Update(current with { Mods = [.. current.Mods, mod with { OriginalIndex = -1 }] }, full: true);
    }

    void Move(int step)
    {
        if (draft is not { } current || CurrentMod() is null || applying) return;
        int target = selected + step;
        if (target < 0 || target >= current.Mods.Length) return;
        var order = (ModValue[])current.Mods.Clone();
        (order[target], order[selected]) = (order[selected], order[target]);
        selected = target;
        Update(current with { Mods = order }, full: true);
    }

    void Update(ItemDraft value, bool full = false)
    {
        if (applying || draft is null || value == draft) return;
        undo.Push(draft);
        redo.Clear();
        draft = value;
        if (full) RefreshDraft(); else RequestPreview();
    }

    void Traverse(Stack<ItemDraft> from, Stack<ItemDraft> to)
    {
        if (applying || draft is null || !from.TryPop(out var previous)) return;
        to.Push(draft);
        draft = previous;
        RefreshDraft();
    }

    void RefreshDraft()
    {
        if (draft is not { } value || original is not { } item) return;
        rendering = true;
        try
        {
            name.Text = value.CustomName ?? "";
            rarity.SelectedIndex = Array.IndexOf(Rarities, value.Rarity);
            level.Text = value.Level.ToString(CultureInfo.InvariantCulture);
            requiredLevel.Text = value.RequiredLevel?.ToString(CultureInfo.InvariantCulture) ?? "";
            quality.Text = value.Quality.ToString(CultureInfo.InvariantCulture);
            quality.IsEnabled = item.HasQuality;
            defence.Text = value.DefenceRoll.ToString(CultureInfo.InvariantCulture);
            defence.IsEnabled = item.HasArmour;
            sockets.Text = value.Sockets;
            sockets.IsEnabled = item.HasSockets;
            identified.IsChecked = value.Identified;
            corrupted.IsChecked = value.Corrupted;
            mirrored.IsChecked = value.Mirrored;
            split.IsChecked = value.Split;
            synthesised.IsChecked = value.Synthesised;
            for (int i = 0; i < influences.Length; i++) influences[i].IsChecked = (value.Influence & (1 << i)) != 0;
            mods.ClearItems();
            foreach (var mod in value.Mods) AddRow(mods, $"{mod.Section}  ·  {ModName(mod)}");
            selected = Math.Clamp(selected, -1, value.Mods.Length - 1);
            mods.SelectedIndex = selected;
            RefreshModifier();
        }
        finally { rendering = false; }
        RequestPreview();
    }

    string ModName(ModValue mod) => definitions.TryGetValue(mod.Id, out var info) ? Display(info) : mod.Id;

    void RefreshModifier()
    {
        var mod = CurrentMod();
        ModDefinition? definition = mod is null ? null : definitions.GetValueOrDefault(mod.Id);
        bool previous = rendering;
        rendering = true;
        try
        {
            section.IsEnabled = definition?.Encodable == true;
            section.SelectedIndex = mod is null ? -1 : Array.IndexOf(Sections, mod.Section);
            modHeading.Text = mod?.Id ?? "";
            for (int index = 0; index < statValues.Length; index++)
            {
                bool visible = mod is not null && index < mod.Values.Length;
                statNames[index].Visible = statValues[index].Visible = visible;
                if (!visible) continue;
                statNames[index].Text = definition?.Stats.ElementAtOrDefault(index)?.Name ?? $"Value {index + 1}";
                statValues[index].Text = mod!.Values[index].ToString(CultureInfo.InvariantCulture);
                statValues[index].IsEnabled = definition?.Encodable == true;
            }
        }
        finally { rendering = previous; }
    }

    IUiControl? previewRows;

    void RequestPreview()
    {
        if (draft is not { } current || original is not { } source) return;
        effectiveProperties = [];
        RefreshPreview();
        _ = SendPreview(new(++sequence, source.Ticket, current));
    }

    async Task SendPreview(PreviewItem request)
    {
        previewRequest = request.Request;
        await Task.Delay(180);
        Dispatch(() => { if (previewRequest == request.Request) Send(request); });
    }

    void ReceivePreview(PreviewReply reply)
    {
        if (window is null || previewRequest != reply.Request || reply.Error is not null) return;
        effectiveProperties = reply.Properties;
        RefreshPreview();
    }

    void RefreshPreview()
    {
        if (draft is not { } item || original is not { } source) return;
        previewRows?.Destroy();
        previewRows = Frame(preview.ContentContainer, 0, 0, 275, 1);
        int y = 0;
        void Line(string text, string colour = "Colours.White")
        {
            var row = Label(previewRows, text, 0, y, 275);
            row.ForegroundColor = colour;
            y += 22;
        }
        string baseName = baseNames.GetValueOrDefault(item.Base, item.Base);
        string rarityColour = item.Rarity switch
        {
            "Unique" => "rgb(175, 96, 37)", "Rare" => "rgb(255, 255, 119)", "Magic" => "rgb(136, 136, 255)", _ => "Colours.White",
        };
        string displayName = item.CustomName ?? (source.Draft.CustomName is null ? source.Name : baseName);
        title.Text = $"Universal Item Editor   /   {baseName}";
        if (item.Identified && displayName != baseName) Line(displayName, rarityColour);
        Line(baseName, rarityColour);
        Line($"{item.Rarity}   ·   Item level {item.Level}");
        if (source.HasQuality) Line($"Quality {item.Quality}%");
        if (effectiveProperties.Length > 0)
        {
            foreach (var property in effectiveProperties) Line(property);
        }
        else if (item.Base == source.Draft.Base)
        {
            Line(source.Requirements);
            string[] labels = ["Armour", "Evasion", "Energy Shield"];
            for (int i = 0; i < labels.Length; i++)
            {
                int min = source.MinDefences[i], max = source.MaxDefences[i];
                int roll = item.DefenceRoll == 32 ? 0 : item.DefenceRoll;
                if (max > 0) Line($"{labels[i]}  {min + ((long)(max - min) * roll + 15) / 31}");
            }
        }
        if (item.Sockets.Length > 0) Line($"Sockets  {item.Sockets}");
        if (!item.Identified) Line("Unidentified", "rgb(180, 55, 55)");
        if (item.Corrupted) Line("Corrupted", "rgb(180, 55, 55)");
        if (item.Mirrored) Line("Mirrored");
        if (item.Split) Line("Split");
        if (item.Synthesised) Line("Synthesised");
        foreach (var group in item.Mods.GroupBy(mod => mod.Section))
        {
            if (group.Key == "Explicit" && !item.Identified) continue;
            Line(group.Key, "rgb(172, 151, 110)");
            foreach (var mod in group)
                Line($"{ModName(mod)}  {string.Join(", ", mod.Values)}", "rgb(136, 136, 255)");
        }
        previewRows.SetHeight(y);
        preview.SetMaxScrollOffset(Math.Max(0, y - 520));
        preview.UpdateContentBounds();
    }

    void Apply()
    {
        if (applying || original is null || draft is null) return;
        if (!ValidFields(out _, out _, out _, out _) || statValues.Any(box => box.Visible && !Parse(box.Text, out _)))
        {
            status.Text = "Check the numeric fields before applying.";
            return;
        }
        itemRequest = ++sequence;
        applying = Send(new ApplyItem(itemRequest, original.Ticket, draft));
        if (applying)
        {
            status.Text = "Saving…";
            _ = ExpireRequest(itemRequest);
        }
        else itemRequest = 0;
    }
}
