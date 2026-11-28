/*
 * Imlight
 * Copyright (C) 2026 Niduus
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU Affero General Public License for more details.
 *
 * You should have received a copy of the GNU Affero General Public License
 * along with this program. If not, see <http://www.gnu.org/licenses/>.
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Imlight.Setup;

/// <summary>
/// What the game overlay shows. Plain data only: texts and boxes with their look. Nothing in it runs; a design read from
/// a file is checked and every number kept in range (<see cref="Clean"/>), so a shared design can never do more than
/// draw.
/// </summary>
internal sealed class OverlayDesign {

    internal const string FILE = "overlay.json";
    internal const string SHARE_EXTENSION = ".ahziaeloverlay";
    internal const string CREDIT_TEXT = "Ahziael made by Niduus";
    internal const int MAX_ELEMENTS = 40;

    /// <summary>The server's own texts and boxes, in the server's spiraldb-extra/Customs folder (OverlayGate reads it).</summary>
    internal const string SERVER_FILE = "ServerOverlay.json";

    /// <summary>What the linked server sent last, kept beside overlay.json so both copies (Ahziael, on its own) see it.</summary>
    internal const string FROM_SERVER_FILE = "overlay-server.json";

    /// <summary>The game window a design is laid out on: sizes and places are in pixels of a 1280 x 720 window.</summary>
    internal const double REFERENCE_W = 1280;
    internal const double REFERENCE_H = 720;

    /// <summary>
    /// How much bigger a game window of this size (device-independent pixels) draws the design than the 1280 x 720 one it
    /// is set up on. The same for width and height, so nothing is stretched; corners and sides keep their pieces.
    /// </summary>
    internal static double Fit(double width, double height)
        => width <= 0 || height <= 0 ? 1 : Math.Clamp(Math.Min(width / REFERENCE_W, height / REFERENCE_H), 0.6, 4);

    /// <summary>The least room every other text and box keeps from the Ahziael line, so nothing ever covers it.</summary>
    internal const double CREDIT_CLEARANCE = 4;

    /// <summary>
    /// Off: the texts and boxes you made are hidden. The Ahziael line and the sparkle button always show.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How the "Ahziael made by Niduus | version" line looks. Its words and its corner can't change.</summary>
    public OverlayElement Credit { get; set; } = DefaultCredit();

    public List<OverlayElement> Elements { get; set; } = [];

    internal static OverlayElement DefaultCredit() => new() {
        Kind = OverlayElement.TEXT, Name = "Ahziael credit", Anchor = OverlayAnchor.BottomLeft, X = 10, Y = 8,
        Text = CREDIT_TEXT, Size = 13, Bold = true,
        Fill = new OverlayPaint { Kind = OverlayPaint.LINEAR, Color1 = "#FFFFFFFF", Color2 = "#FFC9B6FF", Angle = 90 },
        Background = new OverlayPaint { Kind = OverlayPaint.SOLID, Color1 = "#8C140F28" },
        CornerRadius = 6, Padding = 6, Opacity = 1, Shadow = true, ShadowColor = "#C0000000", ShadowBlur = 4, ShadowY = 1,
    };

    /// <summary>The words the credit line shows, with the app's version.</summary>
    internal static string CreditLine(string version) => $"{CREDIT_TEXT} | {version}";

    // ---------------------------------------------------------------------
    // Reading and saving
    // ---------------------------------------------------------------------

    private static readonly JsonSerializerOptions s_json = new() {
        WriteIndented = true, PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter() },
        // Big numbers or deep nesting in a shared file are refused rather than read.
        MaxDepth = 8,
    };

    internal static string PathIn(string installFolder) => Path.Combine(installFolder, FILE);

    /// <summary>Where saved design files go by default: Ahziael's own folder, never the desktop.</summary>
    internal static string DesignsFolder(string installFolder) {
        var folder = Path.Combine(installFolder, "Overlay designs");
        try {
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return installFolder;
        }

        return folder;
    }

    internal static OverlayDesign Load(string installFolder) => LoadFile(PathIn(installFolder));

    /// <summary>
    /// The design in the file; a new one only when there is no file. A file that can't be read (another copy of Ahziael
    /// writing it, an update's backup or a virus checker holding it, or a broken file) never comes back empty: the last
    /// good copy beside it is used, and the unreadable one is kept aside before anything can be saved over it.
    /// </summary>
    internal static OverlayDesign LoadFile(string path) {
        if (TryLoadFile(path) is { } design) {
            return design;
        }

        KeepAside(path);

        return TryLoadFile(path + BACKUP) ?? new OverlayDesign();
    }

    /// <summary>The last good copy of a design file, written beside it whenever it is saved with something on it.</summary>
    internal const string BACKUP = ".last-good";

    /// <summary>The design in the file, a new one when there is no file, or null when it can't be read just now.</summary>
    internal static OverlayDesign? TryLoadFile(string path) {
        for (var attempt = 0; ; attempt++) {
            try {
                if (!File.Exists(path)) {
                    return new OverlayDesign();
                }

                if (new FileInfo(path).Length >= 12 * 1024 * 1024) {
                    return null;
                }

                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);

                return FromJsonTolerant(reader.ReadToEnd());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                if (attempt >= 4) {
                    return null;
                }

                System.Threading.Thread.Sleep(50 * (attempt + 1));
            }
        }
    }

    // An unreadable design file is copied aside (once per minute at most) so a save can't lose it for good.
    private static void KeepAside(string path) {
        try {
            if (File.Exists(path) && new FileInfo(path).Length > 0) {
                File.Copy(path, $"{path}.unreadable-{DateTime.Now:yyyyMMdd-HHmm}", overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            // Still held: the last good copy is used and the file itself isn't touched until it can be read.
        }
    }

    internal void Save(string installFolder) => SaveFile(PathIn(installFolder));

    internal void SaveFile(string path) {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var json = ToJson();
        var temp = path + ".tmp";
        File.WriteAllText(temp, json);
        File.Move(temp, path, true);
        if (Elements.Count > 0) {
            try {
                File.WriteAllText(temp, json);
                File.Move(temp, path + BACKUP, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                // The design itself is saved; the spare copy waits for the next save.
            }
        }
    }

    /// <summary>
    /// A design from its JSON, like <see cref="FromJson"/>, but a piece Ahziael can't read (one from a newer or older
    /// Ahziael) is left out instead of the whole design. Null when it is not a design at all.
    /// </summary>
    internal static OverlayDesign? FromJsonTolerant(string json) {
        if (FromJson(json) is { } whole) {
            return whole;
        }

        try {
            if (System.Text.Json.Nodes.JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 8 }) is not System.Text.Json.Nodes.JsonObject root) {
                return null;
            }

            var design = new OverlayDesign();
            foreach (var (key, value) in root) {
                if (value is null) {
                    continue;
                }

                try {
                    switch (key.ToLowerInvariant()) {
                        case "enabled":
                            design.Enabled = value.Deserialize<bool>(s_json);
                            break;
                        case "credit":
                            design.Credit = value.Deserialize<OverlayElement>(s_json) ?? DefaultCredit();
                            break;
                        case "elements" when value is System.Text.Json.Nodes.JsonArray elements:
                            foreach (var element in elements) {
                                try {
                                    if (element?.Deserialize<OverlayElement>(s_json) is { } piece) {
                                        design.Elements.Add(piece);
                                    }
                                }
                                catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException or InvalidOperationException) {
                                    // That one piece is left out.
                                }
                            }

                            break;
                    }
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException or InvalidOperationException) {
                    // That part keeps its default.
                }
            }

            return design.Clean();
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException) {
            return null;
        }
    }

    internal string ToJson() => JsonSerializer.Serialize(this, s_json);

    /// <summary>A design from its JSON, cleaned; null when it is not a design.</summary>
    internal static OverlayDesign? FromJson(string json) {
        try {
            return JsonSerializer.Deserialize<OverlayDesign>(json, s_json)?.Clean();
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException) {
            return null;
        }
    }

    /// <summary>
    /// Every piece gets its own Id, and a Parent that is another piece of the same list, never itself or one of its own
    /// children (so a family can't go round in a circle); anything else is cleared.
    /// </summary>
    internal static void FixFamily(List<OverlayElement> elements) {
        var ids = new HashSet<string>();
        foreach (var e in elements) {
            if (e.Id.Length == 0 || !ids.Add(e.Id)) {
                e.Id = OverlayElement.NewId();
                ids.Add(e.Id);
            }
        }

        var byId = elements.ToDictionary(e => e.Id);
        foreach (var e in elements) {
            if (e.Parent.Length == 0) {
                continue;
            }

            // Up the family from the parent: reaching this one again, or a missing one, ends it.
            var seen = new HashSet<string> { e.Id };
            var at = e.Parent;
            while (at.Length > 0) {
                if (!seen.Add(at) || !byId.TryGetValue(at, out var up)) {
                    e.Parent = "";
                    break;
                }

                at = up.Parent;
            }
        }
    }

    internal OverlayDesign Copy() => FromJson(ToJson()) ?? new OverlayDesign();

    /// <summary>
    /// Every value back in range. The credit line keeps the look people gave it, but its words, its place and that it is
    /// shown always come from the program ("It can not be repositioned or disabled or moved in anyway").
    /// </summary>
    internal OverlayDesign Clean() {
        // The same object stays (the designer keeps hold of it).
        var credit = Credit ??= DefaultCredit();
        var look = DefaultCredit();
        credit.Clean();

        // Who it is, where it is and that it is there: never up to anyone.
        credit.Kind = OverlayElement.TEXT;
        credit.Name = look.Name;
        credit.Text = look.Text;
        credit.Anchor = look.Anchor;
        credit.X = look.X;
        credit.Y = look.Y;
        credit.Width = 0;
        credit.Height = 0;
        credit.Rotation = 0;
        credit.Visible = true;
        credit.Locked = false;
        credit.Id = "";
        credit.Parent = "";
        credit.From = "";
        credit.Layer = 0;
        credit.Spacing = 0;
        credit.Picture = "";
        credit.Action = look.Action;
        credit.Command = "";
        credit.CheatHow = look.CheatHow;

        // Always readable: big enough, not faded away, and the letters always have a colour.
        credit.Size = Math.Max(credit.Size, 10);
        credit.Opacity = Math.Max(credit.Opacity, 0.6);
        if (credit.Fill.IsNone || !Seen(credit.Fill.Color1) || credit.Fill.Kind != OverlayPaint.SOLID && !Seen(credit.Fill.Color2)) {
            credit.Fill = look.Fill;
        }

        Elements = (Elements ?? []).Where(e => e is not null).Take(MAX_ELEMENTS).Select(e => e.Clean()).ToList();
        FixFamily(Elements);

        return this;
    }

    // A letter colour at least 60% solid (colours are #AARRGGBB once cleaned).
    private static bool Seen(string color) =>
        color.Length == 9 && int.TryParse(color.AsSpan(1, 2), System.Globalization.NumberStyles.HexNumber, null, out var alpha) && alpha >= 0x99;

    /// <summary>Puts the Ahziael line's look back to how Ahziael ships it.</summary>
    internal void ResetCreditLook() {
        var credit = Credit ??= DefaultCredit();
        var look = DefaultCredit();
        foreach (var property in typeof(OverlayElement).GetProperties()) {
            if (property.CanWrite) {
                property.SetValue(credit, property.GetValue(look));
            }
        }
    }

}

internal enum OverlayAnchor { TopLeft, Top, TopRight, Left, Center, Right, BottomLeft, Bottom, BottomRight }

/// <summary>One text, box or button of the overlay.</summary>
internal sealed class OverlayElement {

    internal const string TEXT = "Text";
    internal const string BOX = "Box";
    internal const string PICTURE = "Picture";

    /// <summary>
    /// A text that can be clicked in game: it runs its <see cref="Action"/>. Only buttons take clicks; everything
    /// else on the overlay lets them through to the game.
    /// </summary>
    internal const string BUTTON = "Button";

    /// <summary>
    /// The minimap: a map of what is around the wizard in this game window, from the server (quest steps, quest givers,
    /// mobs, bosses, sigils, doors, other wizards). How it looks and what it shows is in <see cref="Map"/>. Like a box it
    /// has no words and lets clicks through to the game.
    /// </summary>
    internal const string MINIMAP = "Minimap";

    /// <summary>
    /// The Quest Tracker: the wizard's quests in this game window, from the server. Clicking a quest picks it; its way is drawn
    /// on the Minimap only. Its choices are in <see cref="Quests"/>.
    /// </summary>
    internal const string QUEST_TRACKER = "QuestTracker";

    /// <summary>
    /// Bot Alerts: where the Quest Team's and Ultimus's alerts show on a game, and how they look. Over a game it draws
    /// nothing itself; a new alert shows at the top in the middle in its look, wrapped to stay inside the window, with an
    /// Acknowledge button that takes it away. Without one in the design, alerts show in Ahziael only.
    /// </summary>
    internal const string BOT_ALERTS = "BotAlerts";

    /// <summary>
    /// The Ultimus Spectator add-on: a second minimap, centred on Ultimus where he is, with his quest's way on it. It never
    /// replaces the player's Minimap, and needs one on the overlay too. Its look is in <see cref="Map"/>, like a minimap's.
    /// </summary>
    internal const string ULTIMUS_MAP = "UltimusMap";

    /// <summary>The Ultimus Spectator's quest box: Ultimus's health, area, quest now with its step and way (never the player's).</summary>
    internal const string ULTIMUS_QUEST = "UltimusQuest";

    /// <summary>
    /// The Ultimus Spectator's battle box: his hand, pips, what he casts and why, and the enemies. Over a game it shows only
    /// while Ultimus is in a battle.
    /// </summary>
    internal const string ULTIMUS_SPELLS = "UltimusSpells";

    internal const int MAX_TEXT = 300;
    internal const int MAX_COMMAND = 200;

    /// <summary>Largest picture kept in a design, in bytes of the file (PNG, JPEG, GIF or BMP only).</summary>
    internal const int MAX_PICTURE_BYTES = 200 * 1024;

    internal static readonly string[] PICTURE_FITS = ["Fit", "Fill", "Stretch"];

    public string Kind { get; set; } = TEXT;

    /// <summary>What a button does when clicked: one of <see cref="OverlayAction"/>'s kinds.</summary>
    public string Action { get; set; } = OverlayAction.COMMAND;

    /// <summary>
    /// For <see cref="OverlayAction.COMMAND"/>: the chat command run on the server as the one who clicks
    /// (".tp Ravenwood"). For <see cref="OverlayAction.CHEAT"/>: the cheat's name. Plain words, never code.
    /// </summary>
    public string Command { get; set; } = "";

    /// <summary>For a cheat button: Use (press it), On, Off, or Switch (on when off, off when on).</summary>
    public string CheatHow { get; set; } = OverlayAction.USE;
    public string Name { get; set; } = "";

    /// <summary>Its own name for the family links (made by Ahziael).</summary>
    public string Id { get; set; } = "";

    /// <summary>
    /// The Id of the piece it belongs to, or empty for the game window. A child is pinned to a corner or side of its
    /// parent instead of the window, so it moves with it, and is hidden when its parent is.
    /// </summary>
    public string Parent { get; set; } = "";

    internal static string NewId() => Guid.NewGuid().ToString("N")[..10];
    public bool Visible { get; set; } = true;

    /// <summary>
    /// The words. {version} is Ahziael's version, {server} the server's address, {time} and {date} the clock.
    /// </summary>
    public string Text { get; set; } = "";

    public OverlayAnchor Anchor { get; set; } = OverlayAnchor.TopLeft;

    /// <summary>Higher layers are drawn over lower ones; the same layer keeps the list's order.</summary>
    public int Layer { get; set; }

    /// <summary>
    /// When this one would lap over another, it is moved off it so this much room is left between them. 0: it may lap
    /// over others (text on a box). It always keeps clear of the Ahziael line.
    /// </summary>
    public double Spacing { get; set; }

    /// <summary>How far in from the corner or edge it is pinned to, at 100% scale.</summary>
    public double X { get; set; }

    public double Y { get; set; }

    /// <summary>A box's size; for a text, 0 is as wide as its words (more makes it wrap).</summary>
    public double Width { get; set; }

    public double Height { get; set; }

    public string Font { get; set; } = "";
    public double Size { get; set; } = 16;
    public bool Bold { get; set; }
    public bool Italic { get; set; }
    public bool Underline { get; set; }
    public bool Strikethrough { get; set; }
    public double LetterSpacing { get; set; }
    public double LineHeight { get; set; }

    /// <summary>Left, Center or Right, for a text that wraps.</summary>
    public string Align { get; set; } = "Left";

    public OverlayPaint Fill { get; set; } = new() { Kind = OverlayPaint.SOLID, Color1 = "#FFFFFFFF" };
    public OverlayPaint Background { get; set; } = new();
    public string BorderColor { get; set; } = "#00000000";
    public double BorderWidth { get; set; }
    public double CornerRadius { get; set; }
    public double Padding { get; set; }

    public bool Shadow { get; set; }
    public string ShadowColor { get; set; } = "#C0000000";
    public double ShadowBlur { get; set; } = 4;
    public double ShadowX { get; set; }
    public double ShadowY { get; set; } = 1;

    /// <summary>0 (invisible) to 1.</summary>
    public double Opacity { get; set; } = 1;

    /// <summary>Degrees, clockwise.</summary>
    public double Rotation { get; set; }

    /// <summary>Locked in place in the designers: it can't be dragged or sized by mistake (the boxes still change it).</summary>
    public bool Locked { get; set; }

    /// <summary>A picture's file, as base64 (only PNG, JPEG, GIF and BMP; checked in <see cref="Clean"/>). Only data: nothing in it runs.</summary>
    public string Picture { get; set; } = "";

    /// <summary>How a picture fills its box: Fit (whole picture), Fill (covers, cropped) or Stretch.</summary>
    public string PictureFit { get; set; } = "Fit";

    /// <summary>For a minimap: what it shows and how (null for anything else).</summary>
    public OverlayMap? Map { get; set; }

    /// <summary>For a Quest Tracker: what it shows and how (null for anything else).</summary>
    public OverlayQuestList? Quests { get; set; }

    /// <summary>
    /// The add-on widget it was put on from ("add-on name/widget name"), so the Add-ons list can show what is on the
    /// overlay; empty for a piece made by hand.
    /// </summary>
    public string From { get; set; } = "";

    /// <summary>
    /// For an Ultimus Spectator piece: who it watches. Empty is Ultimus; <see cref="WATCH_TEAM"/> is the Quest Team
    /// Spectator, which shows one Quest Team wizard at a time, picked with the "Next Quest Team member" button. Its own
    /// feed, map and quest box, so it never changes what the Ultimus Spectator shows, and both can be on the overlay at
    /// once.
    /// </summary>
    public string Watch { get; set; } = "";

    internal const string WATCH_TEAM = "QuestTeam";

    internal bool WatchesTeam => IsUltimus && Watch == WATCH_TEAM;

    /// <summary>
    /// The Spectate Anyone add-on: the host, on the server's own PC, watches anyone in the game (players, Ultimus, the TCO7
    /// and the Quest Team), one at a time, with its own feed, map and quest box.
    /// </summary>
    internal const string WATCH_ANYONE = "Anyone";

    internal bool WatchesAnyone => IsUltimus && Watch == WATCH_ANYONE;

    /// <summary>A box, a picture or a minimap: no words (a button has words).</summary>
    internal bool IsBox => Kind is BOX or PICTURE or MINIMAP or QUEST_TRACKER or ULTIMUS_MAP or ULTIMUS_QUEST or ULTIMUS_SPELLS;

    internal bool IsMinimap => Kind == MINIMAP;

    internal bool IsQuestTracker => Kind == QUEST_TRACKER;

    internal bool IsBotAlerts => Kind == BOT_ALERTS;

    internal bool IsUltimusMap => Kind == ULTIMUS_MAP;

    /// <summary>Any of the Ultimus Spectator's pieces (they need the Minimap on the overlay too).</summary>
    internal bool IsUltimus => Kind is ULTIMUS_MAP or ULTIMUS_QUEST or ULTIMUS_SPELLS;

    internal bool IsPicture => Kind == PICTURE;

    internal bool IsButton => Kind == BUTTON;

    internal OverlayElement Clean() {
        Kind = Kind is BOX or PICTURE or BUTTON or MINIMAP or QUEST_TRACKER or BOT_ALERTS or ULTIMUS_MAP or ULTIMUS_QUEST or ULTIMUS_SPELLS ? Kind : TEXT;
        Map = Kind is MINIMAP or ULTIMUS_MAP ? (Map ?? new OverlayMap()).Clean() : null;
        Quests = Kind == QUEST_TRACKER ? (Quests ?? new OverlayQuestList()).Clean() : null;
        Picture = Kind == PICTURE ? CleanPicture(Picture) : "";
        PictureFit = PICTURE_FITS.Contains(PictureFit) ? PictureFit : "Fit";
        Action = OverlayAction.KINDS.Contains(Action) ? Action : OverlayAction.COMMAND;
        Watch = Kind is ULTIMUS_MAP or ULTIMUS_QUEST or ULTIMUS_SPELLS && Watch is WATCH_TEAM or WATCH_ANYONE ? Watch : "";
        Command = Trim(Command, MAX_COMMAND).Replace("\n", " ").Trim();
        CheatHow = OverlayAction.HOWS.Contains(CheatHow) ? CheatHow : OverlayAction.USE;
        Name = Trim(Name, 40);
        From = Trim(From, 120);
        Id = new string((Id ?? "").Where(char.IsAsciiLetterOrDigit).Take(32).ToArray());
        Parent = new string((Parent ?? "").Where(char.IsAsciiLetterOrDigit).Take(32).ToArray());
        Text = Trim(Text, MAX_TEXT);
        if (!Enum.IsDefined(Anchor)) {
            Anchor = OverlayAnchor.TopLeft;
        }

        X = Range(X, -4000, 4000);
        Y = Range(Y, -4000, 4000);
        Width = Range(Width, 0, 4000);
        Layer = Math.Clamp(Layer, 0, 99);
        Spacing = Range(Spacing, 0, 500);
        Height = Range(Height, 0, 4000);
        Font = Trim(Font, 80);
        Size = Range(Size, 4, 200, 16);
        LetterSpacing = Range(LetterSpacing, -10, 50);
        LineHeight = Range(LineHeight, 0, 300);
        Align = Align is "Center" or "Right" ? Align : "Left";
        Fill = (Fill ?? new OverlayPaint()).Clean();
        Background = (Background ?? new OverlayPaint()).Clean();
        BorderColor = OverlayPaint.CleanColor(BorderColor, "#00000000");
        BorderWidth = Range(BorderWidth, 0, 40);
        CornerRadius = Range(CornerRadius, 0, 500);
        Padding = Range(Padding, 0, 200);
        ShadowColor = OverlayPaint.CleanColor(ShadowColor, "#C0000000");
        ShadowBlur = Range(ShadowBlur, 0, 50);
        ShadowX = Range(ShadowX, -50, 50);
        ShadowY = Range(ShadowY, -50, 50);
        Opacity = Range(Opacity, 0, 1, 1);
        Rotation = Range(Rotation, -360, 360);

        return this;
    }

    /// <summary>The picture if it is a real, small enough PNG, JPEG, GIF or BMP; otherwise none.</summary>
    internal static string CleanPicture(string? base64) {
        if (string.IsNullOrEmpty(base64) || base64.Length > MAX_PICTURE_BYTES * 4 / 3 + 8) {
            return "";
        }

        try {
            var bytes = Convert.FromBase64String(base64);
            var known = bytes.Length > 8 && (
                (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) // PNG
                || (bytes[0] == 0xFF && bytes[1] == 0xD8) // JPEG
                || (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46) // GIF
                || (bytes[0] == 0x42 && bytes[1] == 0x4D)); // BMP

            return known && bytes.Length <= MAX_PICTURE_BYTES ? base64 : "";
        }
        catch (FormatException) {
            return "";
        }
    }

    private static string Trim(string? text, int max) {
        text = new string((text ?? "").Where(c => c == '\n' || !char.IsControl(c)).ToArray());

        return text.Length > max ? text[..max] : text;
    }

    internal static double Range(double value, double min, double max, double fallback = 0)
        => double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

}

/// <summary>
/// What an overlay button can do. Each is a fixed choice made in the designer; a design file only names one, so a shared
/// design can't make a button do anything else.
/// </summary>
internal static class OverlayAction {

    /// <summary>Runs a chat command on the server, as the player who clicked, with that player's own rights.</summary>
    internal const string COMMAND = "Command";

    /// <summary>Uses one of the player's cheats on the server (the host's settings decide which they may use).</summary>
    internal const string CHEAT = "Cheat";

    /// <summary>
    /// Presses a mob (creature) cheat whose When is "pressed", by name, in the battle of the wizard who clicked.
    /// </summary>
    internal const string MOB_CHEAT = "MobCheat";

    /// <summary>Opens the overlay designer.</summary>
    internal const string DESIGNER = "Designer";

    /// <summary>Shows or hides the player's own texts, boxes and buttons (not the server's or the Ahziael line).</summary>
    internal const string TOGGLE_MINE = "ToggleMine";

    /// <summary>Brings Ahziael's window to the front.</summary>
    internal const string OPEN_AHZIAEL = "OpenAhziael";

    /// <summary>The Quest Team Spectator: watch the next Quest Team wizard (Ice, Life, Death, Storm, then Ice again).</summary>
    internal const string TEAM_NEXT = "TeamNext";

    /// <summary>Pauses Ultimus's AI for an hour, or resumes it. Only on the PC that runs the server.</summary>
    internal const string PAUSE_AI = "PauseAI";

    /// <summary>
    /// The Quest Team Spectator: watch one chosen member. The button's Command names it: Freya, Terra, Anubis or Chaac
    /// (or its school: Ice, Life, Death, Storm).
    /// </summary>
    internal const string TEAM_WATCH = "TeamWatch";

    /// <summary>
    /// The spectators' Go to button: takes the wizard in that game window right next to the bot watched (.ultimus tp,
    /// or.questteam tp and the member watched now). Command: "ultimus" or "questteam".
    /// </summary>
    internal const string SPECTATE_GOTO = "SpectateGoTo";

    /// <summary>Spectate Anyone: watch the next one in the server's list (Command "back" for the one before).</summary>
    internal const string ANYONE_NEXT = "AnyoneNext";

    /// <summary>Spectate Anyone: watch the one named in the button's Command (a wizard's name, or the start of it).</summary>
    internal const string ANYONE_WATCH = "AnyoneWatch";

    internal static readonly string[] KINDS = [COMMAND, CHEAT, MOB_CHEAT, DESIGNER, TOGGLE_MINE, OPEN_AHZIAEL, TEAM_NEXT, PAUSE_AI, TEAM_WATCH, SPECTATE_GOTO,
        ANYONE_NEXT, ANYONE_WATCH];

    // The minimap's own buttons (not a choice in the designer): full screen or back, closer, farther.
    internal const string MAP_FULL = "MapFull";
    internal const string MAP_IN = "MapIn";
    internal const string MAP_OUT = "MapOut";

    // A Quest Tracker's own lines (not a choice in the designer): pick a quest (its way shows on the minimap), fold a list.
    internal const string QUEST_PICK = "QuestPick";
    internal const string QUEST_FOLD = "QuestFold";
    internal const string QUEST_SCROLL = "QuestScroll";

    // A spectator quest box's Track line (not a choice in the designer): Command "ultimus|<choice>" or "team|<choice>", the
    // choice "main" or a dungeon quest's id.
    internal const string SPECTATE_TRACK = "SpectateTrack";

    // A spectator box's top line (not a choice in the designer): folds the quest or spells box down to it. Command
    // "ultimus|quest", "team|spells" and so on.
    internal const string BOX_FOLD = "BoxFold";

    // The OK button under an Ahziael note on a game (a Quest Team alert): takes the note away.
    internal const string DISMISS_NOTE = "DismissNote";

    /// <summary>The words for each kind in the designer.</summary>
    internal static readonly string[] LABELS = [
        "Run an Imlight or Ahziael command", "Use one of my player cheats", "Set off a mob (creature) cheat", "Open the overlay designer", "Show or hide my own pieces", "Open Ahziael",
        "Quest Team Spectator: next member", "Pause or resume Ultimus's AI (1 hour)", "Quest Team Spectator: watch one member",
        "Spectator: go to the bot watched", "Spectate Anyone: next one (or \"back\")", "Spectate Anyone: watch someone by name",
    ];

    internal const string USE = "Use";
    internal const string ON = "On";
    internal const string OFF = "Off";
    internal const string SWITCH = "Switch";

    internal static readonly string[] HOWS = [USE, ON, OFF, SWITCH];

    internal static readonly string[] HOW_LABELS = ["Use it (a \"When pressed\" cheat)", "Turn it on", "Turn it off", "Switch it on or off"];

    /// <summary>True when the action goes to the server (the others happen on this PC).</summary>
    internal static bool ToServer(string kind) => kind is COMMAND or CHEAT or MOB_CHEAT;

}

/// <summary>A colour or a gradient.</summary>
internal sealed class OverlayPaint {

    internal const string NONE = "None";
    internal const string SOLID = "Solid";
    internal const string LINEAR = "Linear";
    internal const string RADIAL = "Radial";

    internal static readonly string[] KINDS = [NONE, SOLID, LINEAR, RADIAL];

    public string Kind { get; set; } = NONE;

    /// <summary>#AARRGGBB or #RRGGBB.</summary>
    public string Color1 { get; set; } = "#FFFFFFFF";

    public string Color2 { get; set; } = "#FF000000";

    /// <summary>Empty: a gradient of two colours; set, a third colour in the middle.</summary>
    public string Color3 { get; set; } = "";

    /// <summary>A straight gradient's direction in degrees: 0 left to right, 90 top to bottom.</summary>
    public double Angle { get; set; }

    internal bool IsNone => Kind == NONE;

    internal OverlayPaint Clean() {
        Kind = KINDS.Contains(Kind) ? Kind : NONE;
        Color1 = CleanColor(Color1, "#FFFFFFFF");
        Color2 = CleanColor(Color2, "#FF000000");
        Color3 = string.IsNullOrWhiteSpace(Color3) ? "" : CleanColor(Color3, "");
        Angle = OverlayElement.Range(Angle, -360, 360);

        return this;
    }

    /// <summary>The colour as #AARRGGBB, or <paramref name="fallback"/> when it is not one.</summary>
    internal static string CleanColor(string? text, string fallback) {
        text = (text ?? "").Trim();
        if (!text.StartsWith('#')) {
            text = "#" + text;
        }

        var hex = text[1..];
        if (hex.Length == 6) {
            hex = "FF" + hex;
        }

        return hex.Length == 8 && hex.All(Uri.IsHexDigit) ? "#" + hex.ToUpperInvariant() : fallback;
    }

}

/// <summary>
/// What a minimap shows and how. Plain choices and colours only.
/// </summary>
internal sealed class OverlayMap {

    /// <summary>Turns with the wizard (the way they face is always up); off, north is always up.</summary>
    public bool Turn { get; set; } = true;

    /// <summary>How far from the middle to the edge, in game units (smaller is closer in).</summary>
    public double Zoom { get; set; } = 2200;

    public bool Round { get; set; } = true;

    /// <summary>How big the icons are, in pixels at 100%.</summary>
    public double IconSize { get; set; } = 9;

    /// <summary>Names beside bosses, sigils and doors (and NPCs on the full screen map).</summary>
    public bool Names { get; set; } = true;

    public double NameSize { get; set; } = 10;

    /// <summary>The place's name at the top of the map.</summary>
    public bool Place { get; set; } = true;

    /// <summary>Swaps left and right, in case the map comes out mirrored on some game.</summary>
    public bool Mirror { get; set; }

    /// <summary>The area's streets, grass, water and walls under the icons (from the server).</summary>
    public bool Streets { get; set; } = true;

    public double StreetsOpacity { get; set; } = 0.9;

    /// <summary>The game's own map page of the area under the streets and icons (read from the game files; lines up roughly).</summary>
    public bool GamePicture { get; set; }

    public double GamePictureOpacity { get; set; } = 0.85;

    public string PathColor { get; set; } = "#FFB9A47C";
    public string GrassColor { get; set; } = "#FF3C6236";
    public string WaterColor { get; set; } = "#FF3A6BAA";
    public string WallColor { get; set; } = "#FF1C1C26";
    public string WoodColor { get; set; } = "#FF8A6440";

    public bool Npcs { get; set; } = true;
    public bool Mobs { get; set; } = true;
    public bool Bosses { get; set; } = true;
    public bool Sigils { get; set; } = true;
    public bool Doors { get; set; } = true;
    public bool Chests { get; set; } = true;
    public bool Wizards { get; set; } = true;

    public string NpcColor { get; set; } = "#C0E6E6F0";
    public string MobColor { get; set; } = "#FFFF5050";
    public string BossColor { get; set; } = "#FFFF2D6E";
    public string SigilColor { get; set; } = "#FFB57CFF";
    public string DoorColor { get; set; } = "#FF4ADE80";
    public string ChestColor { get; set; } = "#FFD69A4A";
    public string WizardColor { get; set; } = "#FF5FE1FF";
    public string TeamColor { get; set; } = "#FF6BFF8A";
    public string YouColor { get; set; } = "#FFFFFFFF";
    public string TextColor { get; set; } = "#FFFFFFFF";

    // Everything else about its look.

    /// <summary>Creatures, wizards and the map glide between updates (off: they jump to each new spot).</summary>
    public bool Glide { get; set; } = true;

    public bool ShowNorth { get; set; } = true;
    public string NorthColor { get; set; } = "#FFFF6B6B";
    public bool ShowRing { get; set; } = true;
    public string RingColor { get; set; } = "#30FFFFFF";

    /// <summary>How big your arrow is, times the icon size.</summary>
    public double YouSize { get; set; } = 1.5;

    /// <summary>The colour round each icon.</summary>
    public string OutlineColor { get; set; } = "#D0000000";

    /// <summary>Teammates off the map show as an arrow on its edge.</summary>
    public bool EdgeArrows { get; set; } = true;

    public bool MobNames { get; set; }
    public bool NpcNames { get; set; }
    public bool Levels { get; set; }

    /// <summary>A dark band under names, so they read on any ground.</summary>
    public bool NameBackground { get; set; }

    /// <summary>Where the place's name goes: Bottom or Top.</summary>
    public string PlaceAt { get; set; } = "Bottom";

    // Each kind's icon size, times the icon size.
    public double MobSize { get; set; } = 1;
    public double BossSize { get; set; } = 1;
    public double NpcSize { get; set; } = 1;
    public double SigilSize { get; set; } = 1;
    public double DoorSize { get; set; } = 1;
    public double ChestSize { get; set; } = 1;
    public double WizardSize { get; set; } = 1;

    public bool Walls { get; set; } = true;
    public bool Trees { get; set; } = true;
    public string TreeColor { get; set; } = "#B0213A26";

    // More detail.

    /// <summary>A soft patch round every creature, joined into areas.</summary>
    public bool MobAreas { get; set; } = true;

    public string MobAreaColor { get; set; } = "#33FF5050";

    /// <summary>How far round each creature its patch reaches (game units).</summary>
    public double MobAreaSize { get; set; } = 450;

    /// <summary>How many creatures are in each area, over it.</summary>
    public bool MobAreaCount { get; set; } = true;

    /// <summary>
    /// Each street's mob areas from the game's spawn data: one outlined area round each group of mobs, there even while
    /// they wait to respawn.
    /// </summary>
    public bool SpawnAreas { get; set; } = true;

    public string SpawnAreaColor { get; set; } = "#40FF4A3A";

    /// <summary>The line round each mob area: where a mob can pull a wizard into a battle.</summary>
    public bool SpawnEdge { get; set; } = true;

    public string SpawnEdgeColor { get; set; } = "#E0FF3A2E";

    /// <summary>A boss's area in its own colour.</summary>
    public string SpawnBossColor { get; set; } = "#E0C060FF";

    /// <summary>The walk each mob takes inside its area, as a thin dotted line.</summary>
    public bool SpawnWalks { get; set; }

    public string SpawnWalkColor { get; set; } = "#A0FF8A5A";

    /// <summary>Who spawns in each area, their levels and how many at once, over it.</summary>
    public bool SpawnNames { get; set; } = true;

    /// <summary>A ring round each boss.</summary>
    public bool BossGlow { get; set; } = true;

    /// <summary>What each chest is (wooden or silver) under it.</summary>
    public bool ChestNames { get; set; }

    /// <summary>A name that would cover another moves above its icon, or is left out.</summary>
    public bool TidyNames { get; set; } = true;

    // Zoom and more.

    /// <summary>+ and - buttons on the minimap's corner, to see closer or farther in the game (kept on this PC).</summary>
    public bool ZoomButtons { get; set; } = true;

    /// <summary>How much one press of + or - zooms (times).</summary>
    public double ZoomStep { get; set; } = 1.4;

    /// <summary>The closest and farthest the minimap and the full screen map can zoom (game units to the edge).</summary>
    public double ZoomMin { get; set; } = 300;

    public double ZoomMax { get; set; } = 30000;

    /// <summary>A soft wedge the way you face.</summary>
    public bool ViewCone { get; set; }

    public string ViewConeColor { get; set; } = "#40FFFFFF";

    /// <summary>Grid lines every GridSize game units.</summary>
    public bool Grid { get; set; }

    public double GridSize { get; set; } = 1000;
    public string GridColor { get; set; } = "#26FFFFFF";

    /// <summary>A thin line round the edge of the ground you can walk on.</summary>
    public bool GroundEdge { get; set; }

    public string GroundEdgeColor { get; set; } = "#80000000";

    /// <summary>Names in their icon's colour (else the Words colour).</summary>
    public bool NamesInKindColor { get; set; }

    /// <summary>The full screen button on the minimap's corner (over the game).</summary>
    public bool FullButton { get; set; } = true;

    /// <summary>Space round the full screen map, in pixels at 100%.</summary>
    public double FullMargin { get; set; } = 36;

    public string FullBackground { get; set; } = "#F00C101C";

    /// <summary>Names of NPCs on the full screen map.</summary>
    public bool FullNames { get; set; } = true;

    /// <summary>How far the full screen map shows (game units); 0 = 2.5 times the minimap. Kept as you zoom it.</summary>
    public double FullZoom { get; set; }

    // Even more detail.

    /// <summary>Shops, trainers, potions, the bank, the Bazaar and other NPCs with a job get a lettered badge in their own colour.</summary>
    public bool NpcJobs { get; set; } = true;

    public string JobColor { get; set; } = "#FFFFD24A";

    /// <summary>The job's word (Shop, Trainer, Potions...) under each of those NPCs.</summary>
    public bool JobNames { get; set; } = true;

    /// <summary>Health and mana wisps on the ground.</summary>
    public bool Wisps { get; set; } = true;

    public string WispHealthColor { get; set; } = "#FFFF4A6A";
    public string WispManaColor { get; set; } = "#FF4AA8FF";

    /// <summary>Crossed swords where a battle is going on right now.</summary>
    public bool Battles { get; set; } = true;

    public string BattleColor { get; set; } = "#FFFFB020";

    /// <summary>Anything on another floor (above or below you) is faded, with a small up or down arrow.</summary>
    public bool Floors { get; set; } = true;

    /// <summary>How far above or below you something has to be to count as another floor (game units).</summary>
    public double FloorGap { get; set; } = 350;

    /// <summary>How see-through things on another floor are (0 hidden, 1 not faded).</summary>
    public double FloorFade { get; set; } = 0.45;

    public string FloorColor { get; set; } = "#FFE6E6F0";

    internal OverlayMap Copy() => (OverlayMap) MemberwiseClone();

    /// <summary>
    /// Sets how much the map shows at once: 0 just the map (no names but bosses, sigils and doors), 1 as it comes, 2 names
    /// of mobs and chests with levels, 3 everything (every name, NPCs too).
    /// </summary>
    internal void Detail(int level) {
        Npcs = Mobs = Bosses = Sigils = Doors = Chests = Wizards = true;
        Names = Place = Walls = Trees = Streets = true;
        MobAreas = level >= 1;
        SpawnAreas = SpawnEdge = level >= 1;
        SpawnNames = level >= 2;
        SpawnWalks = level >= 3;
        MobAreaCount = BossGlow = level >= 1;
        MobNames = Levels = ChestNames = level >= 2;
        NpcNames = level >= 3;
        FullNames = level >= 1;
        NpcJobs = Wisps = Battles = Floors = true;
        JobNames = level >= 1;
        TidyNames = level < 3;
        if (level == 0) {
            Npcs = false;
        }
    }

    internal OverlayMap Clean() {
        Zoom = OverlayElement.Range(Zoom, 300, 12000, 2200);
        IconSize = OverlayElement.Range(IconSize, 4, 30, 9);
        NameSize = OverlayElement.Range(NameSize, 6, 30, 10);
        StreetsOpacity = OverlayElement.Range(StreetsOpacity, 0, 1, 0.9);
        GamePictureOpacity = OverlayElement.Range(GamePictureOpacity, 0, 1, 0.85);
        PathColor = OverlayPaint.CleanColor(PathColor, "#FFB9A47C");
        GrassColor = OverlayPaint.CleanColor(GrassColor, "#FF3C6236");
        WaterColor = OverlayPaint.CleanColor(WaterColor, "#FF3A6BAA");
        WallColor = OverlayPaint.CleanColor(WallColor, "#FF1C1C26");
        WoodColor = OverlayPaint.CleanColor(WoodColor, "#FF8A6440");
        NpcColor = OverlayPaint.CleanColor(NpcColor, "#C0E6E6F0");
        MobColor = OverlayPaint.CleanColor(MobColor, "#FFFF5050");
        BossColor = OverlayPaint.CleanColor(BossColor, "#FFFF2D6E");
        SigilColor = OverlayPaint.CleanColor(SigilColor, "#FFB57CFF");
        DoorColor = OverlayPaint.CleanColor(DoorColor, "#FF4ADE80");
        ChestColor = OverlayPaint.CleanColor(ChestColor, "#FFD69A4A");
        WizardColor = OverlayPaint.CleanColor(WizardColor, "#FF5FE1FF");
        TeamColor = OverlayPaint.CleanColor(TeamColor, "#FF6BFF8A");
        YouColor = OverlayPaint.CleanColor(YouColor, "#FFFFFFFF");
        TextColor = OverlayPaint.CleanColor(TextColor, "#FFFFFFFF");
        NorthColor = OverlayPaint.CleanColor(NorthColor, "#FFFF6B6B");
        RingColor = OverlayPaint.CleanColor(RingColor, "#30FFFFFF");
        OutlineColor = OverlayPaint.CleanColor(OutlineColor, "#D0000000");
        // Trees in a dark green, not the walls' near black; the old default moves over.
        TreeColor = OverlayPaint.CleanColor(TreeColor == "#D91C1C26" ? "#B0213A26" : TreeColor, "#B0213A26");
        FullBackground = OverlayPaint.CleanColor(FullBackground, "#F00C101C");
        MobAreaColor = OverlayPaint.CleanColor(MobAreaColor, "#33FF5050");
        SpawnAreaColor = OverlayPaint.CleanColor(SpawnAreaColor, "#40FF4A3A");
        SpawnEdgeColor = OverlayPaint.CleanColor(SpawnEdgeColor, "#E0FF3A2E");
        SpawnBossColor = OverlayPaint.CleanColor(SpawnBossColor, "#E0C060FF");
        SpawnWalkColor = OverlayPaint.CleanColor(SpawnWalkColor, "#A0FF8A5A");
        ViewConeColor = OverlayPaint.CleanColor(ViewConeColor, "#40FFFFFF");
        GridColor = OverlayPaint.CleanColor(GridColor, "#26FFFFFF");
        GroundEdgeColor = OverlayPaint.CleanColor(GroundEdgeColor, "#80000000");
        GridSize = OverlayElement.Range(GridSize, 100, 20000, 1000);
        ZoomStep = OverlayElement.Range(ZoomStep, 1.05, 4, 1.4);
        ZoomMin = OverlayElement.Range(ZoomMin, 100, 30000, 300);
        ZoomMax = Math.Max(ZoomMin, OverlayElement.Range(ZoomMax, 100, 60000, 30000));
        MobAreaSize = OverlayElement.Range(MobAreaSize, 100, 3000, 450);
        YouSize = OverlayElement.Range(YouSize, 0.3, 5, 1.5);
        MobSize = OverlayElement.Range(MobSize, 0.2, 5, 1);
        BossSize = OverlayElement.Range(BossSize, 0.2, 5, 1);
        NpcSize = OverlayElement.Range(NpcSize, 0.2, 5, 1);
        SigilSize = OverlayElement.Range(SigilSize, 0.2, 5, 1);
        DoorSize = OverlayElement.Range(DoorSize, 0.2, 5, 1);
        ChestSize = OverlayElement.Range(ChestSize, 0.2, 5, 1);
        WizardSize = OverlayElement.Range(WizardSize, 0.2, 5, 1);
        FullMargin = OverlayElement.Range(FullMargin, 0, 250, 36);
        FullZoom = FullZoom <= 0 || !double.IsFinite(FullZoom) ? 0 : Math.Clamp(FullZoom, 300, 30000);
        PlaceAt = PlaceAt == "Top" ? "Top" : "Bottom";
        JobColor = OverlayPaint.CleanColor(JobColor, "#FFFFD24A");
        WispHealthColor = OverlayPaint.CleanColor(WispHealthColor, "#FFFF4A6A");
        WispManaColor = OverlayPaint.CleanColor(WispManaColor, "#FF4AA8FF");
        BattleColor = OverlayPaint.CleanColor(BattleColor, "#FFFFB020");
        FloorColor = OverlayPaint.CleanColor(FloorColor, "#FFE6E6F0");
        FloorGap = OverlayElement.Range(FloorGap, 100, 3000, 350);
        FloorFade = OverlayElement.Range(FloorFade, 0, 1, 0.45);

        return this;
    }

}
