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
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Imlight.Setup.Blocks;

namespace Imlight.Setup;

/// <summary>
/// The app's window: Play (this server, other private servers), Lookup (every command and ID, and each spell's card in
/// ManagerWindow.Spells.cs), Bosses (a boss's
/// stats and deck, ManagerWindow.Bosses.cs), Server (start, stop, randomizer, log), Settings, Accounts, Game Files and Tools.
/// </summary>
internal sealed partial class ManagerWindow : Window {

    // The colours are the Manager's theme (ManagerTheme.cs), shared with the block editor and the Customs tab's areas.
    private static readonly IBrush BACKGROUND = ManagerTheme.BACKGROUND_BRUSH;
    private static readonly IBrush CARD = ManagerTheme.SURFACE_HIGH_BRUSH;
    private static readonly IBrush LINE = ManagerTheme.LINE_BRUSH;
    private static readonly IBrush GOOD = ManagerTheme.Brush(ManagerTheme.GOOD);
    private static readonly IBrush WARN = ManagerTheme.Brush(ManagerTheme.WARN);
    private static readonly IBrush BAD = ManagerTheme.Brush(ManagerTheme.BAD);
    private static readonly IBrush MUTED = ManagerTheme.MUTED_BRUSH;
    private static readonly IBrush LOG_BACK = ManagerTheme.Brush(ManagerTheme.LOG_BACK);
    private static readonly IBrush LOG_TEXT = ManagerTheme.Brush(ManagerTheme.LOG_TEXT);
    private static readonly FontFamily MONO = ManagerTheme.MONO;

    private readonly ServerManager _manager;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };

    // Header and message bar.
    private readonly Border _dot = new() { Width = 9, Height = 9, CornerRadius = new CornerRadius(5), Background = MUTED, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _statusText = new() { Text = "Checking…", Foreground = MUTED, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _statusBadge;
    // At most a few lines: a copied log shown here in full once covered the whole window.
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap, MaxLines = 4, TextTrimming = TextTrimming.CharacterEllipsis };
    // Shows what a background update is doing on the button itself (downloading 40%, building...).
    private readonly Button _updateButton = Primary("Update Ahziael");
    private readonly Border _messageBar = new() { Padding = new Thickness(16, 10), IsVisible = false };

    // Play.
    private readonly Button _playButton = Primary("Play Wizard101");
    private readonly TextBlock _playHelp = Sub("If the server is off, it starts it first.");
    private readonly StackPanel _serverRows = new() { Spacing = 6 };
    private readonly TextBox _newServerName = new() { Watermark = "Name (optional)", Width = 160 };
    private readonly TextBox _newServerHost = new() { Watermark = "Address, such as play.example.com", MinWidth = 260 };
    private readonly TextBox _newServerPort = new() { Watermark = "Port", Width = 90 };
    private readonly SelectableTextBlock _friendAddress = new() { Text = "Finding your address…", FontSize = 16, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _friendResult = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private string? _publicIp;
    // Addresses and ports stay hidden until shown, and hidden again each time the app opens.
    private bool _showFriendAddress;
    private readonly Button _friendAddressToggle = Plain("Show");
    private List<string> _friendResultLines = [];
    private List<string> _friendResultSecrets = [];

    // Server.
    private readonly Button _startButton = Primary("Start server");
    private readonly Button _restartButton = Plain("Restart");
    private readonly Button _stopButton = Plain("Stop server");
    private readonly Border _modesCard;
    private readonly Control _randomizerCard;
    private readonly ToggleSwitch _randomizer = new() { OnContent = "On", OffContent = "Off" };
    private readonly CheckBox _hideDebug = new() { Content = "Hide debug lines", IsChecked = true };
    private readonly CheckBox _hideWarnings = new() { Content = "Hide warnings" };
    // every search with filters like the Gear tab's; the logs had no search at all.
    private readonly TextBox _logSearch = new() { Watermark = "Search the server log, such as error, a wizard's name or a zone" };
    private readonly ComboBox _logLevel = FilterCombo([ANY_FILTER, "Errors", "Warnings", "Warnings and errors", "Information", "Debug"], 180);
    private readonly CheckBox _logRepeated = new() { Content = "Only lines that repeated" };
    private readonly TextBox _clientLogSearch = new() { Watermark = "Search the game log" };
    private readonly CheckBox _follow = new() { Content = "Follow", IsChecked = true };
    private readonly CheckBox _pauseLog = new() { Content = "Pause" };
    private List<string> _shownLog = [];
    // Only the lines in view are drawn (a recycling, virtualizing list), so a long log scrolls and grows smoothly.
    private System.Collections.ObjectModel.ObservableCollection<LogRow> _logRows = [];
    private readonly ItemsControl _logLines = new() {
        ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
        ItemTemplate = new FuncDataTemplate<LogRow>((row, _) => {
            var text = new SelectableTextBlock { FontFamily = MONO, FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
            void Show(LogRow? shown) {
                text.Text = shown?.Text;
                text.Foreground = shown?.Brush;
            }

            Show(row);
            text.DataContextChanged += (_, _) => Show(text.DataContext as LogRow);

            return text;
        }, supportsRecycling: true),
    };
    private readonly TextBlock _logEmpty = new() { Text = "No log yet. Start the server to see it here.", Foreground = MUTED, IsVisible = false };
    private readonly ScrollViewer _logScroll;
    private readonly Control _dieDeleteCard;
    private readonly ToggleSwitch _dieDelete = new() { OnContent = "On", OffContent = "Off" };
    private bool _updatingRandomizer;
    private readonly Border _trainersCard;
    private readonly List<(string Key, string Name, ToggleSwitch Switch)> _trainerSwitches = [
        ("RandomizeSpellRequirements", "Random spell requirements", new() { OnContent = "On", OffContent = "Off" }),
        ("NoSpellRequirements", "No spell requirements", new() { OnContent = "On", OffContent = "Off" }),
        ("NoLevelRequirements", "No level requirements", new() { OnContent = "On", OffContent = "Off" }),
        ("FreeTraining", "Free training (no training points)", new() { OnContent = "On", OffContent = "Off" }),
        ("PlayersCanGainTrainingPoints", "Players can type .gaintp <amount> to get training points", new() { OnContent = "On", OffContent = "Off" }),
        ("RespecAtTrainers", "Mr. Lincoln offers to reset training points", new() { OnContent = "On", OffContent = "Off" }),
        ("VanillaTrainers", "Vanilla trainers: each trainer teaches only its real game spells, with real levels, costs and quests", new() { OnContent = "On", OffContent = "Off" }),
        ("VanillaTrainersSkipQuests", "Vanilla trainers skip quests: spells don't need their quests done first", new() { OnContent = "On", OffContent = "Off" }),
    ];
    private readonly Border _battleCard;
    // [Battle] MaxMonsters: Off (0) keeps the wizards + 1 rule, 1 to 4 is the most monsters a battle holds.
    private readonly ComboBox _maxMonsters = new() {
        ItemsSource = new[] { "Off (normal rule)", "1", "2", "3", "4" }, SelectedIndex = 0, Width = 170,
    };
    // [Battle] EngageReach: how close a wizard walks to a monster to start a battle (0 = the game files' 350).
    private static readonly int[] s_engageReaches = [100, 175, 250, 0];
    private readonly ComboBox _engageReach = new() {
        ItemsSource = new[] { "Close (100)", "Moderate (175, default)", "Far (250)", "Game files (350, very far)" },
        SelectedIndex = 1, Width = 170,
    };
    // [Battle] NoAggroSeconds: how long monsters leave a wizard alone after a won battle (0 = no wait).
    private static readonly int[] s_noAggroSeconds = [0, 3, 6, 12, 20, 30];
    private readonly ComboBox _noAggro = new() {
        ItemsSource = new[] { "No wait", "3 seconds", "6 seconds", "12 seconds (default)", "20 seconds", "30 seconds" },
        SelectedIndex = 3, Width = 170,
    };
    private readonly List<(string Section, string Key, string Name, ToggleSwitch Switch)> _battleSwitches = [
        ("Battle", "ManaOnFizzle", "Reduce mana even if fizzle", new() { OnContent = "On", OffContent = "Off" }),
        ("Battle", "StandInDecks", "Stand-in decks: creatures whose real deck nobody has (most from Mirage on) play the school deck of their rank, not six starter spells", new() { OnContent = "On", OffContent = "Off" }),
        ("SpellFusion", "Enabled", "Spell Fusion: drag one card of a Fusion Formula onto its other card in battle to fuse them (.fusions lists yours)", new() { OnContent = "On", OffContent = "Off" }),
        ("SpellFusion", "NeedFormula", "Spell Fusion needs the Fusion Formula learned first (off: every fusion works for everyone)", new() { OnContent = "On", OffContent = "Off" }),
        ("Instance", "AdvancedMode", "Advanced Mode: dungeon sigils offer the game's Advanced Mode button (harder copies with stronger creatures; .advanced on/off in chat)", new() { OnContent = "On", OffContent = "Off" }),
        ("Battle", "UnlimitedMana", "Unlimited mana (spells cost none, the Commons refills it)", new() { OnContent = "On", OffContent = "Off" }),
        ("Battle", "BattleWisps", "Battles drop health, mana and gold wisps (how many per wizard and how many seconds they stay under Settings, Battle)", new() { OnContent = "On", OffContent = "Off" }),
        ("Battle", "BattleWispsPerPlayer", "Each wizard gets their own battle wisps that only they can take", new() { OnContent = "On", OffContent = "Off" }),
        ("RecyclingBin", "Enabled", "Recycling Bin: thrown-away items wait in the game's Recycling Bin window and come back for gold (days and cost under Settings, RecyclingBin; .recyclebin in chat)", new() { OnContent = "On", OffContent = "Off" }),
        ("SecondChanceChest", "Enabled", "Bosses that cheat leave a Second Chance Chest (open it with Crowns for another roll of the boss's drops; cost and uses under Settings, SecondChanceChest)", new() { OnContent = "On", OffContent = "Off" }),
        ("SecondChanceChest", "Free", "Second Chance Chests are free (no Crowns)", new() { OnContent = "On", OffContent = "Off" }),
        ("Battle", "LateJoinersJoinImmediately", "A wizard who joins a battle late plays the current round (off: waits for the next one)", new() { OnContent = "On", OffContent = "Off" }),
        ("Battle", "MobsJoinLate", "Monsters can join a battle late", new() { OnContent = "On", OffContent = "Off" }),
        ("Battle", "NoMobsJoinAfterKill", "No more monsters join a battle once an enemy in it is defeated", new() { OnContent = "On", OffContent = "Off" }),
        ("Battle", "ResetTimerWhenMobJoins", "Card timer starts over when a monster joins the battle", new() { OnContent = "On", OffContent = "Off" }),
        ("Battle", "FastAnimationTiming", "Shorter waits between turns, using animation times measured in the game (extra seconds under Settings, Battle)", new() { OnContent = "On", OffContent = "Off" }),
        ("Battle", "FullPipConserve", "100% pip conserve (a half-used power pip always comes back)", new() { OnContent = "On", OffContent = "Off" }),
        ("Battle", "FullPipConversion", "100% pip conversion (with Pip Conversion gear, a spell's school always turns a normal pip into a power pip)", new() { OnContent = "On", OffContent = "Off" }),
        ("Battle", "NoPipsFromDaybreakerNightbringer", "Daybreaker and Nightbringer do not add pips to card", new() { OnContent = "On", OffContent = "Off" }),
        ("Archmastery", "AllLevels", "Archmastery at every level, not just 50 and up", new() { OnContent = "On", OffContent = "Off" }),
        ("Archmastery", "FromLevel", "Archmastery from level 50 like the game (off: only from gear, jewels and pets)", new() { OnContent = "On", OffContent = "Off" }),
        ("Archmastery", "Creatures", "Creatures use their Archmastery too (school pips, and they set the pace)", new() { OnContent = "On", OffContent = "Off" }),
        ("Battle", "MoonPowerPipsDouble", "Power pips count as 2 for Moon spells", new() { OnContent = "On", OffContent = "Off" }),
        ("Battle", "SchoolPips", "School pips", new() { OnContent = "On", OffContent = "Off" }),
        ("Battle", "AnySchoolPips", "School pips count as any school pips", new() { OnContent = "On", OffContent = "Off" }),
        ("Battle", "GainSchoolPips", "Gain school pips without stats (chance under Settings, Battle)", new() { OnContent = "On", OffContent = "Off" }),
        ("Battle", "RandomSchoolPips", "Random school pips", new() { OnContent = "On", OffContent = "Off" }),
        ("Battle", "ShadowPips", "Shadow pips (min, max and chance under Settings, Battle)", new() { OnContent = "On", OffContent = "Off" }),
        ("Battle", "NaturalShadowPips", "Gain shadow pips without stats", new() { OnContent = "On", OffContent = "Off" }),
        ("Battle", "ShadowMagicNeedsQuest", "Shadow pips only after the quest Shadow Dancer (or shadow pip rating gear), like the game", new() { OnContent = "On", OffContent = "Off" }),
        ("Battle", "CreatureShadowPips", "Creatures can get shadow pips", new() { OnContent = "On", OffContent = "Off" }),
        ("Battle", "RandomCreatureShadowPips", "Creatures get shadow magic only by chance (chance under Settings, Battle)", new() { OnContent = "On", OffContent = "Off" }),
        (REWRITTEN_AI, "Enabled", "Rewritten AI: creatures fight with reason. They target the most threatening wizard (big blade stacks and pips first), only cast cards that make sense (no myth shield when nobody uses myth), set up and hit as a team, and read feeds. Off: they fight as before. Counts from the next round; fine-tuning just below, each creature's own in Database > Bosses", new() { OnContent = "On", OffContent = "Off" }),
        ("Roshambo", "Enabled", "Roshambo decks: creatures fight with Roshambo cards (cards that Clear, Echo or Gambit) in place of their own; counts from the next battle", new() { OnContent = "On", OffContent = "Off" }),
        ("QuestSafety", "Enabled", "Quest safety guards: quests can't leave a wizard stuck (steps that can't start, turned-off NPCs, used-up objects) and a quest taken again doesn't pay twice; players can type .stuck", new() { OnContent = "On", OffContent = "Off" }),
        ("Randomizer", "Tame", "Randomizer: tame mode (creatures, their decks and pips stay normal so quests can be done)", new() { OnContent = "On", OffContent = "Off" }),
        ("Pets", "KeepExtraXp", "Pets keep extra XP when they reach a new age, like the real game (off: it is lost)", new() { OnContent = "On", OffContent = "Off" }),
        ("Pets", "RunningTotalXp", "Pet XP is a running total: XP from earlier ages counts toward the next (off: each age starts over, like the real game)", new() { OnContent = "On", OffContent = "Off" }),
        ("Pets", "DoubleSnackStats", "Double XP & Rewards also doubles snack stats (+15 becomes +30)", new() { OnContent = "On", OffContent = "Off" }),
        ("Pets", "SkipShowsFeedWindow", "Skipping a pet game opens the feed window", new() { OnContent = "On", OffContent = "Off" }),
        ("Pets", "StartAtMaxStats", "New pets start with every stat at the server maximum (off: their own starting stats, like the real game)", new() { OnContent = "On", OffContent = "Off" }),
        ("Pets", "SkipGameRewards", "Skipping a pet game gives its XP and stats (off: only the snack counts)", new() { OnContent = "On", OffContent = "Off" }),
        ("Pets", "ItemFeedCostsEnergy", "Feeding an item to your pet costs pet energy where the game files say so (off: always free)", new() { OnContent = "On", OffContent = "Off" }),
        ("Pets", "WillCasts", "Pet Will Casts: the pet's Will Cast button in battle casts its card (cooldown, uses and happiness from the game files)", new() { OnContent = "On", OffContent = "Off" }),
        ("Pets", "WillCastsFreeReagents", "Will Casts don't cost reagents: locked Will Casts work right away and unlock for free", new() { OnContent = "On", OffContent = "Off" }),
        ("Pets", "WillCastsCostHappiness", "Will Casts cost pet happiness, like the real game (off: free)", new() { OnContent = "On", OffContent = "Off" }),
        ("Jewels", "KeepShatteredJewels", "Jewels taken out of a socket go back to your backpack (off: they shatter unless they are No Shatter)", new() { OnContent = "On", OffContent = "Off" }),
        ("Battle", "DaybreakerNightbringerAddPips", "Daybreaker and Nightbringer add a pip to the card's cost (off: the card costs what it did)", new() { OnContent = "On", OffContent = "Off" }),
        ("Housing", "PlaceAnyAsDecoration", "Houses: place any furniture as decoration (vaults, signs, music players show but do not work yet)", new() { OnContent = "On", OffContent = "Off" }),
        ("Instance", "ResetWhenEmpty", "Dungeons start fresh once everyone has left (off: kept for 10 minutes)", new() { OnContent = "On", OffContent = "Off" }),
        ("Instance", "KeepRoomsWhileInside", "Dungeon rooms stay as they were while anyone is still in the dungeon (towers, side rooms)", new() { OnContent = "On", OffContent = "Off" }),
        ("Instance", "RideCopies", "Rides (the Krokotopia flying ship, airships): each boarding is your own fresh ship that flies (off: one shared ship that stays where it stopped)", new() { OnContent = "On", OffContent = "Off" }),
        ("Instance", "DungeonRecall", "Dungeon Recall: leaving a dungeon by fleeing, losing, Commons, Home or logging out gives the button back in (lasts RecallMinutes, stands still while anyone is inside)", new() { OnContent = "On", OffContent = "Off" }),
        ("Shadow", "ShadowSelf", "Shadow Shrike, Seraph, Sentinel and Trickster give their buffs for their rounds (off: only their pip)", new() { OnContent = "On", OffContent = "Off" }),
        ("Shadow", "Pacts", "Shadow Pacts: each round without the pact's kind on its side adds backlash", new() { OnContent = "On", OffContent = "Off" }),
        ("Shadow", "BacklashDamage", "Backlash hits the caster when their last pact runs out (a share of their health)", new() { OnContent = "On", OffContent = "Off" }),
        ("Shadow", "Creatures", "Shadow creatures: a fed pact may bring the caster's Dark Fiend, Nova, Shepherd, Shrike, Sentinel, Seraph or Trickster in to help", new() { OnContent = "On", OffContent = "Off" }),
        ("Minions", "SapNeedsMinion", "Sap cards (Draw Health, Drain Health, Draw Power) need a minion to sacrifice (off: they work without one)", new() { OnContent = "On", OffContent = "Off" }),
        ("Minions", "OnePerWizard", "One minion per wizard at a time, like the game (a new one replaces the old)", new() { OnContent = "On", OffContent = "Off" }),
        ("Minions", "LeaveWithOwner", "A wizard's minion leaves the battle when its wizard is defeated or leaves", new() { OnContent = "On", OffContent = "Off" }),
        ("Minions", "Taunt", "Mega Taunt and minion Taunts pull enemy attacks; Mega Pacify cards push them away", new() { OnContent = "On", OffContent = "Off" }),
        ("Randomizer", "RandomizeShadowPips", "Randomizer: random shadow pip limits and creature shadow magic", new() { OnContent = "On", OffContent = "Off" }),
        ("Randomizer", "RandomizeItemCards", "Randomizer: random item cards (from gear and pets)", new() { OnContent = "On", OffContent = "Off" }),
        ("Character", "FullRestoreOnLevelUp", "Leveling up fills health, mana and energy to full, like the real game", new() { OnContent = "On", OffContent = "Off" }),
        ("Character", "StartInAdeptGear", "New wizards start in their school's Adept gear, riding their school's Ghulture (PERM)", new() { OnContent = "On", OffContent = "Off" }),
        ("Character", "PlayersCanChangeSchool", "Every player can change their wizard's school with .changeschool (off: only staff)", new() { OnContent = "On", OffContent = "Off" }),
        ("Character", "QuestCatchUpRewards", "Catch-up rewards: when a quest you already finished gives more now (gold, XP, training points, new items or spells), you get the difference at your next login", new() { OnContent = "On", OffContent = "Off" }),
        ("Character", "RefillCrowns", "Crowns refill to the starting amount (amount under Settings, Character)", new() { OnContent = "On", OffContent = "Off" }),
        ("Login Server", "DisableIdleKick", "Disable idle kick (never disconnect idle players)", new() { OnContent = "On", OffContent = "Off" }),
        ("World", "OpenAllDoors", "Open every door (no quest or level needed, such as Nightside)", new() { OnContent = "On", OffContent = "Off" }),
        ("World", "AccessAllWorlds", "Access to all worlds: every character can pick every world at the Spiral Door and use every quest-locked teleporter", new() { OnContent = "On", OffContent = "Off" }),
        ("World", "PlayStateAnimations", "World animations: when a quest or the area changes something (a bubble pops, a gate or Bartleby's mouth opens), it plays its animation on the way (off: it jumps straight to its new look)", new() { OnContent = "On", OffContent = "Off" }),
        ("World", "GoldWispsGiveCrowns", "Gold wisps give crowns as well as gold (how many under Settings, World)", new() { OnContent = "On", OffContent = "Off" }),
        ("Chat", "EnforceWhitelist", "Enforce chat whitelist: red (bad) words from open chat accounts show as \"...\" (off: they go through; text chat accounts stay filtered)", new() { OnContent = "On", OffContent = "Off" }),
        ("PvP", "DuelCircles", "Duel circles: wizards standing on both sides of a house's duel circle (or a Customs duel circle) duel each other", new() { OnContent = "On", OffContent = "Off" }),
        ("PvP", "HouseDuelTakesTurns", "House duel circles take turns, the PvP way (off: both sides act at once)", new() { OnContent = "On", OffContent = "Off" }),
    ];

    // Settings.
    private readonly TextBox _settingSearch = new() { Watermark = "Search settings by name, what they do or their value" };
    // every search with filters like the Gear tab's.
    private static readonly string[] s_settingKinds = [ANY_FILTER, "On/off switches", "Switches that are on", "Switches that are off", "Numbers", "Words", "Empty"];
    private readonly ComboBox _settingSection = FilterCombo([ANY_FILTER], 180);
    private readonly ComboBox _settingKind = FilterCombo(s_settingKinds, 180);
    private readonly CheckBox _settingUnsaved = new() { Content = "Only ones I changed and haven't saved" };
    private readonly StackPanel _settingsList = new() { Spacing = 8 };
    private readonly Dictionary<(string Section, string Key), Setting> _pending = [];
    private readonly Border _saveBar = new() { IsVisible = false, Padding = new Thickness(16, 10) };
    private readonly TextBlock _saveCount = new() { VerticalAlignment = VerticalAlignment.Center };
    private List<(string Section, List<Setting> Settings)> _settings = [];
    private const string PET_CASTING = "PetCasting";
    private readonly TextBox _petCastSearch = new() { Watermark = "Search May Cast cards, such as Aura, Ward, trap, Fire or Tower Shield" };
    private readonly StackPanel _petCastRows = new();
    // The four May Cast chances show as one table: the normal (PvE) chance and the Deckathalon chance side by
    // side.
    private const string PET_CHANCES = "Chances";
    private const string PET_DECKATHALON = "Deckathalon";
    // Each May Cast's own Deckathalon chances; shown next to its [PetCasting] row, not as a section of their own.
    private const string PET_CASTING_DECKATHALON = "PetCastingDeckathalon";
    private readonly Dictionary<string, Setting> _petTowerSettings = new(StringComparer.OrdinalIgnoreCase);
    private static readonly (string Key, string Label)[] PET_CHANCE_ROWS =
        [("OnCast", "Casts a spell"), ("OnDamage", "Takes damage"), ("OnHeal", "Is healed"), ("OnPass", "Passes")];
    private readonly Dictionary<string, Setting> _petChanceSettings = new(StringComparer.OrdinalIgnoreCase);

    // Accounts.
    private readonly TextBox _newUsername = new() { Watermark = "Username", Width = 180 };
    private readonly TextBox _newPassword = new() { Watermark = "Password", PasswordChar = '•', Width = 180 };
    private readonly ComboBox _newLevel = new() { Width = 180 };
    private readonly StackPanel _accountRows = new() { Spacing = 6 };
    private readonly TextBlock _accountsNote = Sub("");
    // every search with filters like the Gear tab's.
    private readonly TextBox _accountSearch = new() { Watermark = "Search accounts by username or account ID" };
    private readonly ComboBox _accountLevel = FilterCombo(new[] { ANY_FILTER }.Concat(PlayerAccounts.AUTH_LEVELS.Select(LevelName)), 170);
    private readonly ComboBox _accountLocked = FilterCombo([ANY_FILTER, "Can log in", "Locked"], 130);
    private readonly ComboBox _accountChat = FilterCombo(new[] { ANY_FILTER }.Concat(PlayerAccounts.CHAT_MODES.Select(ChatModeName)), 140);
    private readonly ComboBox _accountLogin = FilterCombo([ANY_FILTER, "Today", "In the last 7 days", "In the last 30 days", "Not in 30 days", "Never"], 170);
    private readonly NumericUpDown _accountCharsMin = FilterNumber(1);
    private readonly NumericUpDown _accountCharsMax = FilterNumber(1);
    private readonly ComboBox _accountSort = FilterCombo(["Username", "Last online (newest first)", "Made (newest first)", "Most characters", "Level"], 190);
    private List<AccountSummary> _accountList = [];

    // Lookup.
    private readonly TextBox _lookupSearch = new() { Watermark = "Search by name, ID or what it does, such as gold, Fire Cat or 1317127" };
    private readonly ComboBox _lookupKind = new() { ItemsSource = Lookup.KINDS, SelectedIndex = 0, Width = 150 };
    private readonly TextBlock _lookupCount = Sub("");
    // The Lookup tab's filters.
    private readonly ComboBox _lookupSchool = FilterCombo([ANY_FILTER], 130);
    private readonly NumericUpDown _lookupLevelMin = FilterNumber(10);
    private readonly NumericUpDown _lookupLevelMax = FilterNumber(10);
    private readonly NumericUpDown _lookupIdMin = FilterNumber(1000, 150);
    private readonly NumericUpDown _lookupIdMax = FilterNumber(1000, 150);
    private readonly ComboBox _lookupWho = FilterCombo([ANY_FILTER], 200);
    private readonly ComboBox _lookupMadeFor = FilterCombo([ANY_FILTER, "Custom (made for this build)", "Imlight's own"], 200);
    private readonly ComboBox _lookupSort = FilterCombo(Lookup.SORTS, 160);
    private readonly CheckBox _lookupHasCommand = new() { Content = "Only ones with a command" };
    private readonly CheckBox _lookupFavoritesOnly = FavoritesOnlyTick();
    // Teleport areas.
    private readonly ComboBox _lookupWorld = FilterCombo([ANY_FILTER], 150);
    private readonly ComboBox _lookupArea = FilterCombo([ANY_FILTER], 160);
    private readonly ComboBox _lookupAccess = FilterCombo([ANY_FILTER], 140);
    private readonly CheckBox _lookupHideOld = new() { Content = "Hide old and test zones", IsChecked = true };
    private Control? _lookupAreaFilters;
    private readonly ListBox _lookupResults = new() { Background = Brushes.Transparent, Classes = { "compact" } };
    private readonly DispatcherTimer _lookupDelay = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private Lookup? _lookup;
    private DateTime _lookupLoadedFrom;

    // Game files.
    private readonly GameFiles _gameFiles;
    private readonly TextBlock _gameFilesProgress = Sub("");
    private readonly Button _copyGameFiles = Primary("Copy my game files");
    private readonly Button _readGameFiles = Primary("Read my copy");
    private readonly Button _shopResearch = Primary("Save shop research");
    private readonly Button _cancelGameFiles = Plain("Stop");
    private System.Threading.CancellationTokenSource? _gameFilesCancel;

    internal ManagerWindow(ServerManager manager) {
        _manager = manager;
        s_shown = this;
        // The saved overlay (design, grid and add-ons) is read before any page is built. The Overlay page used to be built
        // first, with an empty design: it showed nothing on, and the first change made there saved that empty design over the
        // real one.
        OverlayHost.LoadOnly(manager.InstallFolder);
        _gameFiles = new GameFiles(manager.InstallFolder);
        Title = Edition.NAME;
        Width = 1240;
        Height = 840;
        ManagerTheme.Apply(this);
        MinWidth = 760;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        // The two game modes share one card, a row each (they were a card each, with a single switch in it).
        _randomizerCard = SwitchRow("Randomizer mode", _randomizer,
            "Shuffles schools, spells, drops and more, kept balanced. Fine-tune it under Settings, Randomizer.");
        _randomizerCard.IsVisible = false;
        _dieDeleteCard = SwitchRow("Die = Delete mode", _dieDelete, "A wizard who dies in battle is deleted for good.");
        ToolTip.SetTip(_dieDeleteCard, "If a wizard dies in battle and is still dead when the battle ends, that wizard is deleted for good. " +
            "Fleeing doesn't count, and neither does the tutorial battle.");
        _dieDeleteCard.IsVisible = false;
        _modesCard = Fold("dice", "Customs", "Game modes", "Whole-server modes, for every character.", _randomizerCard, _dieDeleteCard);
        _modesCard.IsVisible = false;
        var trainerRows = new StackPanel { Spacing = 4 };
        foreach (var (key, name, toggle) in _trainerSwitches) {
            var row = SwitchRow(name, toggle);
            if (key == "RandomizeSpellRequirements") {
                ToolTip.SetTip(row, "Each spell that needs another spell first needs a different one from the same trainer instead.");
            }

            trainerRows.Children.Add(row);
        }

        trainerRows.Children.Add(TrainingPointRows());
        // The two long lists of switches start folded shut: they are set once, not on every visit.
        _trainersCard = Shut(Fold("school", "Lookup", "Spell trainers",
            "What trainers ask for before they teach a spell, with or without randomizer mode, and the training points leveling gives.",
            trainerRows));
        _trainersCard.IsVisible = false;
        var battleRows = new StackPanel { Spacing = 4 };
        foreach (var (section, key, name, toggle) in _battleSwitches) {
            var row = SwitchRow(name, toggle);
            if (key == "MobsJoinLate") {
                ToolTip.SetTip(row, "A monster that walks into a battle with a free enemy circle joins it and fights from the next round, " +
                    "like the real game. Off: monsters walk past battles.");
            }

            if (key == "SchoolPips") {
                ToolTip.SetTip(row, "Once every pip slot is full, each round turns a power pip into a school pip of your own school, " +
                    "for spells that cost school pips.");
            }

            battleRows.Children.Add(row);
            if (section == REWRITTEN_AI && key == "Enabled") {
                battleRows.Children.Add(RewrittenAISliders());
            }

            if (key == "MobsJoinLate") {
                battleRows.Children.Add(SwitchRow("Most monsters in a battle", _maxMonsters,
                    "Off: 2 for 1 wizard, 3 for 2, 4 for 3 or 4 (Unicorn Way 1 per wizard). 1 to 4: always that many at most."));
                battleRows.Children.Add(SwitchRow("Reach to start a battle", _engageReach,
                    "How close you must walk to a monster to start a battle. Close is nearly touching it; the game files (350) pull you in from far off."));
                battleRows.Children.Add(SwitchRow("Wait after a won battle", _noAggro,
                    "How long monsters leave you alone after you win, before walking into one starts the next battle."));
            }
        }

        _battleCard = Shut(Fold("sword", "Bosses", "Battle and world",
            "Switches for battles, pips, pets, jewels, houses and the world.",
            battleRows));
        _battleCard.IsVisible = false;
        _logScroll = new ScrollViewer {
            Height = 440,
            Background = LOG_BACK,
            Content = new Border { Padding = new Thickness(12), Child = new StackPanel { Children = { _logEmpty, _logLines } } },
        };

        var tabs = new List<TabItem> {
#if HELLHOUND
            // Hellhound holds only the bots' pages, with its own Watch and Hellhound pages (ManagerWindow.Hellhound.cs).
            Tab(WATCH_TAB, WatchTab),
            Tab(HELLHOUND_TAB, HellhoundTab),
#else
            Tab("Play", PlayTab),
            Tab("Commands", CommandsTab),
            Tab(OVERLAY, OverlayTab),
            Tab(WIKI, WikiTab),
            Tab("Lookup", LookupTab),
            Tab(LOCATIONS, LocationsTab),
            Tab("My Quests", MyQuestsTab),
            Tab("Quests", QuestsTab),
            Tab("Phrases", PhrasesTab),
            Tab("Spells", SpellsTab),
            Tab("Gear", GearTab),
            Tab("Furniture", FurnitureTab),
            Tab("Items", ItemsTab),
            Tab("Badges", BadgesTab),
            Tab("Recipes", RecipesTab),
            Tab("Vendors", VendorsTab),
            Tab("Pet Talents", PetTalentsTab),
            Tab("Pet Derby", PetDerbyTab),
            Tab("Quest Tree", QuestTreeTab),
            Tab("Spell Quests", SpellQuestsTab),
            Tab("Fast Forward", FastForwardTab),
            Tab("Best Gear", BestGearTab),
            Tab("Collect Spells", CollectSpellsTab),
            Tab("Unlearn Spells", UnlearnSpellsTab),
            Tab("Monstrology", MonstrologyTab),
            Tab("Bosses", BossesTab),
            Tab("Player Cheats", PlayerCheatsTab),
            Tab("Customs", CustomsTab),
            Tab("Share", ShareTab),
            Tab("Quest Editor", QuestEditorTab),
            Tab("Guides", GuidesTab),
            Tab(WHATS_NEW, WhatsNewPage),
            Tab(CREDITS, CreditsTab),
            Tab(OVERVIEW, OverviewTab),
            Tab("Server", ServerTab),
            Tab("Game Modes", GameModesTab),
            Tab("Battles and World", BattlesTab),
            Tab("On and Off", TurnedOffTab),
            Tab("What NPCs Give", NpcGivesTab),
            Tab("Teleport Rooms", TeleportRoomsTab),
            Tab("Animations", AnimationsTab),
            Tab("Events", EventsTab),
            Tab("Shops and Codes", ShopsTab),
            Tab("Announcements", AnnouncementsTab),
            Tab("Logs", LogsTab),
            Tab("Settings", SettingsTab),
            Tab("Accounts", AccountsTab),
            Tab("Game Files", GameFilesTab),
            Tab(Edition.NAME, AhziaelTab),
            Tab("Remote", RemoteTab),
            Tab("Account Transfer", AccountTransferTab),
#endif
#if HELLHOUND
            Tab(QUEST_TEAM_TAB, QuestTeamTab),
            Tab(QUEST_TEAM_ISSUES_TAB, QuestTeamIssuesTab),
            Tab(QUEST_TEAM_LOGS_TAB, QuestTeamLogsTab),
            Tab(QUEST_TEAM_WIZARDS_TAB, QuestTeamWizardsTab),
#endif
            // Ultimus's pages are kept where a TCO7 member's page can show them too (ManagerWindow.Tco7.cs).
            Tab(ULTIMUS_TAB, () => UltimusPart(0, UltimusTab)),
            Tab(ULTIMUS_ISSUES_TAB, () => UltimusPart(1, UltimusIssuesTab)),
            Tab(ULTIMUS_LOGS_TAB, () => UltimusPart(2, UltimusLogsTab)),
            Tab(ULTIMUS_AI_TAB, UltimusAiTab),
            Tab(BOT_UPDATES_TAB, BotUpdatesTab),
            Tab(STREET_BOTS_TAB, StreetBotsTab),
            Tab(TRUE_FORM_TAB, TrueFormTab),
            Tab(HIVE_MIND_TAB, HiveMindTab),
        }.Concat(Tco7Tabs()).Concat(FamilyTabs()).Concat(ZoomTabs()).ToDictionary(t => (string) t.Tag!);
        // The side bar's pages, with these tabs inside them (ManagerWindow.Navigation.cs).
        var nav = Navigation(tabs);
        AddHandler(KeyDownEvent, OnShortcutKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        // The header (ManagerWindow.Glass.cs): the app's name with "Created by Niduus" in one panel, the update panel in
        // the middle, the server's state on the right as a badge.
        _statusBadge = ManagerTheme.Badge(_dot, _statusText);
        ToolTip.SetTip(_statusBadge, "The server on this computer. Start and stop it on the Server tab, or on Home.");
        ManagerTheme.PaintBadge(_statusBadge, _statusText, MUTED);
#if HELLHOUND
        var header = HellhoundHeader();
#else
        var header = Header();
#endif

        _messageBar.Child = _message;
        _messageBar.BorderBrush = LINE;
        _messageBar.BorderThickness = new Thickness(0, 1, 0, 0);
        _messageBar.PointerPressed += (_, _) => _messageBar.IsVisible = false;
        _saveBar.Child = new StackPanel {
            Orientation = Orientation.Horizontal, Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center,
            Children = { _saveCount, Action(Plain("Discard"), DiscardSettings), Action(Primary("Save changes"), SaveSettingsAsync) },
        };
        _saveBar.Background = CARD;
        _saveBar.BorderBrush = LINE;
        _saveBar.BorderThickness = new Thickness(0, 1, 0, 0);

        // Every page and tab in a side bar on the left, with Back, Forward and where you are over the tab, over the
        // drifting colours behind everything.
        var body = SideBarLayout(nav);

        Content = new Panel {
            Children = {
                Backdrop(),
                new DockPanel {
                    Children = {
                        WithDock(header, Dock.Top),
                        WithDock(RemoteBanner() ?? new Panel(), Dock.Top),
#if HELLHOUND
                        // "If a issue occures, it will announce it in Ahziael": the Quest Team's banner.
                        WithDock(QuestTeamBanner(), Dock.Top),
#endif
                        WithDock(UltimusBanner(), Dock.Top),
                        WithDock(_messageBar, Dock.Bottom),
                        WithDock(_saveBar, Dock.Bottom),
                        body,
                    },
                },
                // Over everything, shown by Ctrl+K or the search box at the top (ManagerWindow.SearchWindow.cs).
                SearchWindow(),
            },
        };

        _timer.Tick += (_, _) => Refresh();
#if HELLHOUND
        Opened += (_, _) => {
            ManagerApp.WindowShown = true;
            FitToScreen();
            AppLogs.Opened(_manager.InstallFolder);
            Refresh();
            _timer.Start();
            _shownPage = ShownPage();
            HellhoundOpened();
        };
        Closed += (_, _) => {
            _timer.Stop();
            HellhoundClosed();
        };
        OverlayHost.LoadOnly(manager.InstallFolder);
    }
#else
        Opened += async (_, _) => {
            ManagerApp.WindowShown = true;
            FitToScreen();
            AppLogs.Opened(_manager.InstallFolder);
            if (ManagerApp.SafeStart) {
                Say($"Safe start: last time {Edition.NAME} closed while it was opening. The game overlay is off until the next start. " +
                    "Server > Logs shows what happened.", isError: true, log: false);
            }

            Refresh();
            RefreshMissingNotes();
            DailyBackup();
            await LoadPlayAsync();
            _timer.Start();
            // Ahziael's Claude connector (Server > Ahziael > Claude), when it was left on.
            ApplyClaude();
            _shownPage = ShownPage();
            // Instant Update looks every 5 minutes (ManagerWindow.InstantUpdate.cs); it skips while on another PC's server.
            StartInstantUpdate();
            // On another PC's server, this PC's own server and its updates wait until "Back to my PC".
            if (IsRemote) {
                _ = Guard(CheckForUpdateAsync);

                return;
            }

            if (ManagerApp.StartServerOnOpen) {
                await Guard(() => {
                    Say($"Updated to {Edition.NAME} {SelfUpdate.CurrentVersion}. " + _manager.StartServer());

                    return Task.CompletedTask;
                });
            }

            // The first time the app opens after an update, what that update changed (ManagerWindow.WhatsNew.cs).
            // Not waited for, so the update check below runs while it is open.
            var whatsNew = Guard(ShowWhatsNewIfUpdatedAsync);
            _ = Guard(CheckForUpdateAsync);
            // A server update left waiting for a restart is asked about once the What's New window is closed.
            _ = Guard(async () => {
                await whatsNew;
                await OfferServerRestartAsync();
            });
            await Guard(AutoUpdateAsync);
            // Wizard101 patched its messages since the server was built: build it again (ManagerWindow.GamePatch.cs).
            StartGamePatchCheck();
            await Guard(CheckGamePatchAsync);
            await Guard(CheckTypeDumpAsync);
        };
        Closed += (_, _) => {
            _timer.Stop();
            _instantUpdateTimer.Stop();
            _positionTimer.Stop();
            _clientLogTimer.Stop();
            StopClaude();
            OverlayHost.Stop();
        };
        // The game overlay (Play > Overlay): drawn over Wizard101 while Ahziael is open. Not in a safe start.
        if (ManagerApp.SafeStart) {
            OverlayHost.LoadOnly(manager.InstallFolder);
        }
        else {
            OverlayHost.Start(manager.InstallFolder);
        }
    }
#endif

    // ---------------------------------------------------------------------
    // Tabs
    // ---------------------------------------------------------------------

    /// <summary>Loads what a tab shows when it comes into view, and runs only the timers of the tab in view.</summary>
    private async void PageChanged() {
        var shownTab = ShownPage();
        if (shownTab == _shownPage) {
            return;
        }

        _shownPage = shownTab;
        SideBarShown(shownTab);
        // The Ultimus pages show Ultimus, or the TCO7 member whose page is open (ManagerWindow.Tco7.cs).
        UltimusSeatFor(shownTab);
        RefreshMissingNotes();
        switch (shownTab) {
            case "Play": await LoadPlayAsync(); break;
            case "Lookup": await LoadLookupAsync(); break;
            case WIKI: await LoadWikiAsync(); break;
            case "Quests": LoadQuests(); break;
            case "My Quests": LoadMyQuests(force: true); break;
            case "Vendors": await LoadVendorsAsync(); break;
            case "On and Off": await LoadTurnedOffAsync(); break;
            case "What NPCs Give": await LoadNpcGivesAsync(); break;
            case "Teleport Rooms": await LoadTeleportRoomsAsync(); break;
            case "Animations": await LoadAnimationsAsync(); break;
            case "Pet Talents": await LoadPetTalentsAsync(_petTalentPage); break;
            case "Pet Derby": await LoadPetTalentsAsync(_petDerbyPage); break;
            case "Quest Tree": await LoadQuestTreeAsync(); break;
            case "Spell Quests": LoadSpellQuests(); break;
            case "Fast Forward": LoadFastForward(); break;
            case "Best Gear": await LoadBestGearAsync(); break;
            case "Collect Spells": LoadCollectSpells(); break;
            case "Unlearn Spells": LoadUnlearnSpells(); break;
            case "Monstrology": await LoadMonstrologyAsync(); break;
            case "Bosses": await LoadBossesAsync(); break;
            case "Player Cheats": ShowPlayerCheats(); break;
            case "Customs": await LoadCustomsAsync(); break;
            case "Share": await LoadShareAsync(); break;
            case "Quest Editor": LoadQuestEditor(); break;
            // The Make a custom wizard on the Guides tab searches the creature list.
            case "Guides":
                // The wizard may be on the Customs tab's New custom page; it comes back here.
                if (IsCustomPage("new")) {
                    BackToCustoms();
                }

                await LoadBossesAsync();
                UpdateCustomWizard();
                break;
            case "Settings" when _settings.Count == 0: LoadSettings(); break;
            case "Accounts": await LoadAccountsAsync(); break;
            case OVERVIEW: await LoadOverviewRecentAsync(); break;
            case "Account Transfer": await LoadTransferAccountsAsync(); break;
            case WHATS_NEW: await LoadNotesAsync(); break;
        }

        // The position card only reads its file while the Play tab is showing, and the game log only while Logs is.
        if (shownTab == "Play") {
            RefreshPosition();
            _positionTimer.Start();
        }
        else {
            _positionTimer.Stop();
        }

        _questTimer.IsEnabled = shownTab == "Quests";
        _mqTimer.IsEnabled = shownTab == "My Quests";
        _sqTimer.IsEnabled = shownTab == "Spell Quests";

        _logTabShown = shownTab == "Logs";
        if (shownTab == "Logs") {
            RefreshLog();
            RefreshClientLog();
            _clientLogTimer.Start();
        }
        else {
            _clientLogTimer.Stop();
        }
    }


    private Control PlayTab() {
        Action(_playButton, async () => Say(await _manager.PlayHereAsync()));
        ToolTip.SetTip(_friendAddressToggle, "Shows or hides your address and ports. Copy address copies them either way.");
        _friendAddressToggle.Click += (_, _) => {
            _showFriendAddress = !_showFriendAddress;
            _friendAddressToggle.Content = ManagerTheme.ButtonContent(_showFriendAddress ? "Hide" : "Show");
            ShowFriendAddress();
        };
        _playButton.FontSize = 16;
        _playButton.Padding = new Thickness(22, 12);

        return Page(
            Fold("play", "Play", "Play on my server", "Wizard101 on this computer, on your own server.",
                new DockPanel {
                    Children = {
                        WithDock(WithCenter(_playButton), Dock.Right),
                        WithCenter(WithMargin(_playHelp, new Thickness(0, 0, 16, 0))),
                    },
                }),
            Shut(Fold("globe", "Lookup", "Other servers",
                "Play on someone else's private server.",
                WithMargin(_serverRows, new Thickness(0, 0, 0, 4)),
                WithHint(new WrapPanel {
                    Children = {
                        Spaced(_newServerName), Spaced(_newServerHost), Spaced(_newServerPort),
                        Spaced(Action(Plain("Save server"), SaveServerAsync)),
                    },
                }, "Play on someone else's private server with your Wizard101. The live game is blocked, so these only work for private servers."))),
            Fold("users", "Accounts", "Play with friends",
                "Friends join with this address and login port.",
                WithHint(new DockPanel {
                    Children = {
                        WithDock(Row(Action(Primary("Let friends connect"), LetFriendsConnectAsync),
                            Action(Plain("Copy address"), CopyFriendAddressAsync)), Dock.Right),
                        WithDock(WithCenter(WithMargin(_friendAddressToggle, new Thickness(10, 0, 10, 0))), Dock.Right),
                        WithCenter(_friendAddress),
                    },
                }, "Friends on other internet connections join with this address and login port. Click \"Let friends connect\" " +
                   "once: Windows asks to allow the change, and the app asks your router to let friends in. Leave the server running."),
                _friendResult),
            CommandCard(),
            PositionCard());
    }

    private async Task LetFriendsConnectAsync() {
        Say("Opening the way in for friends. Click Yes if Windows asks…");
        var result = await FriendAccess.TurnOnAsync(_manager.InstallFolder);
        _publicIp = result.PublicIp ?? _publicIp;
        ShowFriendAddress();

        _friendResultLines = [
            (result.Firewall ? "✓ " : "✗ ") + result.FirewallNote,
            (result.Router ? "✓ " : "✗ ") + result.RouterNote,
        ];
        if (!result.Router) {
            _friendResultLines.Add($"To open them by hand, forward TCP ports {string.Join(", ", result.Ports)} on your router to " +
                      $"{result.HomeIp ?? "this computer"}.");
        }

        if (result.SharedAddress) {
            _friendResultLines.Add("✗ Your internet company shares one internet address between many homes, so friends cannot reach " +
                      "this computer through the router. Use a free VPN app such as Radmin VPN instead: you and your friend " +
                      "join the same network in it, and your friend uses your Radmin VPN address.");
        }

        _friendResultSecrets = [.. new[] { result.PublicIp, result.HomeIp }.OfType<string>(), .. result.Ports.Select(p => p.ToString())];
        ShowFriendAddress();
        _friendResult.IsVisible = true;
        Say(result.Firewall && result.Router && !result.SharedAddress
            ? "Friends can connect now. Send them the address shown under \"Play with friends\"."
            : "Some of it needs doing by hand. See \"Play with friends\" on the Play tab.",
            isError: !(result.Firewall && result.Router) || result.SharedAddress);
    }

    private async Task CopyFriendAddressAsync() {
        _publicIp ??= await FriendAccess.PublicIpAsync();
        ShowFriendAddress();
        if (_publicIp is null) {
            throw new PanelException("Your address could not be found. Check your internet connection.");
        }

        await CopyAsync($"{_publicIp} {FriendAccess.Ports(_manager.InstallFolder)[0]}", "Copied your address and login port.");
    }

    private void ShowFriendAddress() {
        var port = FriendAccess.Ports(_manager.InstallFolder)[0].ToString();
        _friendAddress.Text = _publicIp is null
            ? "Click \"Let friends connect\" or \"Copy address\" to show your address."
            : $"Address: {Reveal(_publicIp, _showFriendAddress)}    Login port: {Reveal(port, _showFriendAddress)}";
        _friendResult.Text = HideIn(string.Join("\n", _friendResultLines), _showFriendAddress ? [] : _friendResultSecrets);
    }

    /// <summary>An address or a port as it is, or with its letters and digits as dots: "•••.•••.•.••".</summary>
    private static string Reveal(string text, bool shown)
        => shown ? text : string.Concat(text.Select(c => char.IsLetterOrDigit(c) ? '•' : c));

    /// <summary>The text with each of the addresses and ports in it dotted out, longest first so a port inside an address stays whole.</summary>
    private static string HideIn(string text, IEnumerable<string> secrets) {
        foreach (var secret in secrets.Where(s => s.Length > 0).Distinct().OrderByDescending(s => s.Length)) {
            text = text.Replace(secret, Reveal(secret, false));
        }

        return text;
    }

    private readonly TextBox _commandSearch = new() { Watermark = "Search the commands" };
    private readonly ListBox _customCommands = new() { Background = Brushes.Transparent };
    private readonly ListBox _imlightCommands = new() { Background = Brushes.Transparent };

    /// <summary>
    /// Every in-game command, split into the ones made for this build (Custom) and the ones Imlight comes with.
    /// </summary>
    private Control CommandsTab() {
        foreach (var list in new[] { _customCommands, _imlightCommands }) {
            list.ItemTemplate = new FuncDataTemplate<LookupEntry>((entry, _) => entry is null ? new Panel() : LookupRow(entry));
        }

        var custom = new TabItem { Content = _customCommands, FontSize = 15 };
        var imlight = new TabItem { Content = _imlightCommands, FontSize = 15 };
        // every search with filters like the Gear tab's.
        var who = FilterCombo(new[] { ANY_FILTER }.Concat(Lookup.COMMANDS.Select(c => c.Who).Distinct()), 220);
        var needs = FilterCombo([ANY_FILTER, "Nothing after it", "Something after it (a name, number or time)", "Clicking a player first"], 230);
        var sort = FilterCombo(["The usual order", "Name (A to Z)", "Command (A to Z)"], 170);
        var count = Sub("");
        void Render() {
            var words = SearchText.Words(_commandSearch.Text);
            var whoPicked = FilterPick(who);
            IEnumerable<LookupEntry> matches = Lookup.COMMANDS.Where(c => words.All(c.Haystack.Contains)
                && (whoPicked is null || c.Who == whoPicked)
                && needs.SelectedIndex switch {
                    1 => c.Typed?.Contains('<') != true,
                    2 => c.Typed?.Contains('<') == true,
                    3 => c.Help.Contains("Click a player", StringComparison.OrdinalIgnoreCase),
                    _ => true,
                });
            matches = sort.SelectedIndex switch {
                1 => matches.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase),
                2 => matches.OrderBy(c => c.Typed, StringComparer.OrdinalIgnoreCase),
                _ => matches,
            };
            // Commands starred here or in Lookup come first.
            var shown = FavoritesFirst(matches, FAV_LOOKUP, LookupKey).ToList();
            count.Text = FilterCount(shown.Count, Lookup.COMMANDS.Length, "commands");
            _customCommands.ItemsSource = shown.Where(c => c.Custom).ToList();
            _imlightCommands.ItemsSource = shown.Where(c => !c.Custom).ToList();
            custom.Header = $"Custom ({shown.Count(c => c.Custom)})";
            imlight.Header = $"Imlight ({shown.Count(c => !c.Custom)})";
        }

        _commandSearch.TextChanged += (_, _) => Render();
        WhenFiltersChange(Render, who, needs, sort);
        WhenFavoritesChange(FAV_LOOKUP, Render);
        Render();

        return new DockPanel {
            Margin = new Thickness(24, 12, 24, 16), MaxWidth = ManagerTheme.TWO_COLUMN_MAX_WIDTH,
            Children = {
                WithDock(WithMargin(MissingNote("the Custom commands here are made for " + ServerSource.DefaultName +
                    ", so many of them won't work on it.", () => !_manager.HasIdLookup), new Thickness(0, 0, 0, 10)), Dock.Top),
                WithDock(Fold("search", "Commands", "Find a command",
                    "Type them in the game's chat, starting with the dot.",
                    WithHint(_commandSearch, "Custom has the commands made for your build. Imlight has the ones the server comes with. " +
                        "Type them in the game's chat, starting with the dot. Copy command puts the text on your clipboard. " +
                        "Narrow the list by who can use a command and what it needs typed after it."),
                    SearchFilters(SearchFilter("Who can use it", who), SearchFilter("Needs", needs), SearchFilter("Sort by", sort)),
                    count), Dock.Top),
                WithMargin(Card(new TabControl { ItemsSource = new[] { custom, imlight } }), new Thickness(0, 14, 0, 0)),
            },
        };
    }

    private Control LookupTab() {
        _lookupDelay.Tick += (_, _) => {
            _lookupDelay.Stop();
            RenderLookup();
        };
        _lookupSearch.TextChanged += (_, _) => {
            _lookupDelay.Stop();
            _lookupDelay.Start();
        };
        _lookupKind.SelectionChanged += (_, _) => {
            ShowSpellMode();
            if (_lookupAreaFilters is not null) {
                _lookupAreaFilters.IsVisible = (_lookupKind.SelectedItem as string) == Lookup.TELEPORT_AREA;
            }

            RenderLookup();
        };
        _lookupResults.ItemTemplate = new FuncDataTemplate<LookupEntry>((entry, _) => entry is null ? new Panel() : LookupRow(entry));
        WhenFiltersChange(RenderLookup, _lookupSchool, _lookupLevelMin, _lookupLevelMax, _lookupIdMin, _lookupIdMax, _lookupWho,
            _lookupMadeFor, _lookupSort, _lookupHasCommand, _lookupWorld, _lookupArea, _lookupAccess, _lookupHideOld, _lookupFavoritesOnly);
        WhenFavoritesChange(FAV_LOOKUP, RenderLookup);
        WhenFavoritesChange(FAV_SPELLS, RenderSpells);
        _lookupAreaFilters = SearchFilters(
            SearchFilter("World", _lookupWorld),
            SearchFilter("Kind of area", _lookupArea),
            SearchFilter("Access", _lookupAccess),
            SearchTick(_lookupHideOld));
        _lookupAreaFilters.IsVisible = false;
        var filters = SearchFilters(
            SearchFilter("School", _lookupSchool),
            SearchFilter("Level from", _lookupLevelMin),
            SearchFilter("Level to", _lookupLevelMax),
            SearchFilter("ID from", _lookupIdMin),
            SearchFilter("ID to", _lookupIdMax),
            SearchFilter("Who can use the command", _lookupWho),
            SearchFilter("Command made for", _lookupMadeFor),
            SearchFilter("Sort by", _lookupSort),
            SearchTick(_lookupHasCommand),
            SearchTick(_lookupFavoritesOnly));

        // The whole width, as the Database's other tabs.
        return new DockPanel {
            Margin = new Thickness(18, 10, 18, 14),
            Children = {
                WithDock(WithMargin(MissingNote("it doesn't write the lists of IDs this page searches.", () => !_manager.HasIdLookup),
                    new Thickness(0, 0, 0, 10)), Dock.Top),
                WithDock(Fold("search", "Lookup", "Commands and IDs",
                    "Search every command, item, spell, creature, zone and quest.",
                    WithHint(new DockPanel {
                        Children = { WithDock(WithMargin(_lookupKind, new Thickness(8, 0, 0, 0)), Dock.Right), _lookupSearch },
                    }, "Every in-game command, bundle, item, spell, creature, NPC, teleport area and quest. Type commands in the game's chat, " +
                       "starting with the dot. Copy puts the text on your clipboard. Pick Spell on the right to see each spell's card. " +
                       "Leave the box empty to list everything, then narrow it with the filters: school (items, spells and creatures), " +
                       "level (creatures), template ID, who can use a command and whether it was made for this build. Pick Teleport area on " +
                       "the right for every zone you can teleport to, with filters for its world, kind and access, and a Teleport button. " +
                       "Click the star on a row to make it a favorite: favorites show first."),
                    filters,
                    _lookupAreaFilters,
                    _lookupCount), Dock.Top),
                WithMargin(Card(new Panel { Children = { _lookupResults, SpellView() } }), new Thickness(0, 14, 0, 0)),
            },
        };
    }

    private Control ServerTab() {
        Action(_startButton, () => Task.FromResult(Say(_manager.StartServer())));
        Action(_restartButton, async () => {
            if (await ConfirmAsync("Restart the server? Everyone playing is disconnected.")) {
                Say(await _manager.RestartServerAsync());
            }
        });
        Action(_stopButton, async () => {
            if (await ConfirmAsync("Stop the server? Everyone playing is disconnected.")) {
                Say(await Task.Run(() => _manager.StopServer()));
            }
        });
        Danger(_stopButton);
        _randomizer.IsCheckedChanged += async (_, _) => {
            if (!_updatingRandomizer) {
                await Guard(() => SetRandomizerAsync(_randomizer.IsChecked == true));
            }
        };
        _dieDelete.IsCheckedChanged += async (_, _) => {
            if (!_updatingRandomizer) {
                await Guard(() => SetDieDeleteAsync(_dieDelete.IsChecked == true));
            }
        };
        foreach (var (key, name, toggle) in _trainerSwitches) {
            toggle.IsCheckedChanged += async (_, _) => {
                if (!_updatingRandomizer) {
                    await Guard(() => SetTrainerSwitchAsync(key, name, toggle.IsChecked == true));
                }
            };
        }

        foreach (var (section, key, name, toggle) in _battleSwitches) {
            toggle.IsCheckedChanged += async (_, _) => {
                if (!_updatingRandomizer) {
                    await Guard(() => SetSwitchAsync(section, key, name, toggle.IsChecked == true));
                }
            };
        }

        _noAggro.SelectionChanged += async (_, _) => {
            if (!_updatingRandomizer && _noAggro.SelectedIndex >= 0) {
                await Guard(() => SetNoAggroSecondsAsync(s_noAggroSeconds[_noAggro.SelectedIndex]));
            }
        };

        _engageReach.SelectionChanged += async (_, _) => {
            if (!_updatingRandomizer && _engageReach.SelectedIndex >= 0) {
                await Guard(() => SetEngageReachAsync(s_engageReaches[_engageReach.SelectedIndex]));
            }
        };

        _maxMonsters.SelectionChanged += async (_, _) => {
            if (!_updatingRandomizer && _maxMonsters.SelectedIndex >= 0) {
                await Guard(() => SetMaxMonstersAsync(_maxMonsters.SelectedIndex));
            }
        };

        foreach (var box in new[] { _hideDebug, _hideWarnings }) {
            box.IsCheckedChanged += (_, _) => RefreshLog();
        }

        return Page(
            Fold("power", "Server", "Start and stop",
                "Closing this window stops the server.",
                WithHint(Row(_startButton, _restartButton, _stopButton),
                    "Start the server here. It gets the game files from your Wizard101 folder by itself. Closing this window stops it.")),
            ServerSourceCard());
    }

    // The Game Rules page: the cards that change how the game plays, which all sat on the Server tab, a tab for each
    // kind.
    private Control GameModesTab() => Page(RulesWaitNote(), _modesCard, _trainersCard);

    private Control BattlesTab() => Page(RulesWaitNote(), _battleCard, TamedDropsCard(), PlantGrowthCard());

    private Control EventsTab() => Page(EventsCard());

    private Control ShopsTab() => Page(CodesCard(), MemberBenefitsCard(), CrownShopCard(), LoyaltyStoreCard(), BazaarBotCard(), KioskBotCard());

    private readonly List<TextBlock> _rulesWaitNotes = [];

    /// <summary>Says why a Game Rules tab is empty before the server has made its settings file.</summary>
    private TextBlock RulesWaitNote() {
        var note = Sub("These switches show once the server is installed and has made its settings. Click \"Update Ahziael\" at the top once, or start the server on the Server tab.");
        _rulesWaitNotes.Add(note);

        return note;
    }

    private Control SettingsTab() {
        // A short wait after the last key, as the Lookup search does, so typing a word shows its matches once.
        _settingDelay.Tick += (_, _) => {
            _settingDelay.Stop();
            UiTiming.Measure("search settings", RenderSettings);
        };
        _settingSearch.TextChanged += (_, _) => {
            _settingDelay.Stop();
            _settingDelay.Start();
        };
        _petCastSearch.TextChanged += (_, _) => {
            var query = _settingSearch.Text?.Trim() ?? "";
            var settings = _settings.FirstOrDefault(g => g.Section == PET_CASTING).Settings ?? [];
            RenderPetCastRows(settings.Where(s => query.Length == 0
                || SearchText.Matches($"{PET_CASTING} {s.Key} {SearchText.SplitCamel(s.Key)} {s.Help}", query)).ToList());
        };

        WhenFiltersChange(RenderSettings, _settingSection, _settingKind, _settingUnsaved);

        return Page(
            Fold("search", "Settings", "Find a setting",
                "Changes apply the next time the server starts.",
                WithHint(_settingSearch, "Every setting in the server's Imlight.ini. Changes apply the next time the server starts. " +
                    "Search by its name, what it does or the value it has now, or narrow it to one section or kind of setting."),
                SearchFilters(SearchFilter("Section", _settingSection), SearchFilter("Kind", _settingKind), SearchTick(_settingUnsaved))),
            _settingsList);
    }

    private Control AccountsTab() {
        _newLevel.ItemsSource = PlayerAccounts.AUTH_LEVELS.Select(LevelName).ToList();
        _newLevel.SelectedIndex = 0;
        WhenFiltersChange(RenderAccounts, _accountSearch, _accountLevel, _accountChat, _accountLocked, _accountLogin, _accountCharsMin, _accountCharsMax, _accountSort);

        // One card: the accounts, and the boxes to add one under them (they were two cards).
        return Page(
            Fold("users", "Accounts", "Accounts", "Accounts can only be changed while the server is running.",
                new DockPanel {
                    Children = { WithDock(Action(Plain("Refresh"), LoadAccountsAsync), Dock.Right), WithCenter(_accountsNote) },
                },
                _accountSearch,
                SearchFilters(SearchFilter("Level", _accountLevel), SearchFilter("Chat", _accountChat), SearchFilter("Can log in", _accountLocked),
                    SearchFilter("Last online", _accountLogin), SearchFilter("Characters from", _accountCharsMin),
                    SearchFilter("Characters to", _accountCharsMax), SearchFilter("Sort by", _accountSort)),
                _accountRows,
                new TextBlock { Text = "New account", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0) },
                new WrapPanel {
                    Children = {
                        Spaced(_newUsername), Spaced(_newPassword), Spaced(_newLevel),
                        Spaced(Action(Primary("Create account"), CreateAccountAsync)),
                    },
                }));
    }

    private CheckBox AutoUpdateBox() {
        var box = new CheckBox {
            Content = "Update by itself when a new version is out",
            IsChecked = _manager.AutoUpdate,
        };
        ToolTip.SetTip(box, "Checked each time this app opens. Off until you turn it on; your choice is saved on this PC and kept through updates.");
        box.IsCheckedChanged += (_, _) => SaveUpdateChoice(() => _manager.AutoUpdate = box.IsChecked == true, box.IsChecked == true
            ? "Ahziael now looks for a new version each time it opens and gets it ready by itself. This is saved on this PC."
            : "Ahziael no longer updates by itself when it opens. Update Ahziael at the top still works any time.");

        return box;
    }

    /// <summary>Saves an update choice on this PC; a choice that could not be saved says so instead of failing.</summary>
    private void SaveUpdateChoice(Action save, string done) {
        try {
            save();
            Say(done);
        }
        catch (PanelException ex) {
            Say(ex.Message, isError: true);
        }
    }

    private Control AutoInstallSwitch() {
        var toggle = new ToggleSwitch { OnContent = "On", OffContent = "Off", IsChecked = _manager.AutoInstallUpdates };
        toggle.IsCheckedChanged += (_, _) => SaveUpdateChoice(() => _manager.AutoInstallUpdates = toggle.IsChecked == true, toggle.IsChecked == true
            ? "New versions now install by themselves when they are ready, without asking. If the server is running, it restarts with the update."
            : "The app asks before it restarts into a new version again.");

        var row = SwitchRow("Install updates automatically", toggle, "Restarts Ahziael into a new version without asking first. The server keeps running; when an update changes its program, it restarts after a 2-minute warning in the game, once nobody is in a battle.");
        ToolTip.SetTip(row, "When a new version has downloaded and built, the app restarts into it without asking \"Yes\" first. " +
            "If the server is running it restarts too, so anyone playing is disconnected for a moment.");

        return row;
    }

    private Control IgnoreBotsForRestartSwitch() {
        var toggle = new ToggleSwitch { OnContent = "On", OffContent = "Off", IsChecked = _manager.RestartIgnoresBots };
        toggle.IsCheckedChanged += (_, _) => SaveUpdateChoice(() => _manager.RestartIgnoresBots = toggle.IsChecked == true, toggle.IsChecked == true
            ? "Update restarts no longer wait for the server's bots: only for people playing and their battles."
            : "Update restarts wait again for the server's bots to leave dungeons (up to 2 hours) and finish their battles.");

        var row = SwitchRow("Ignore bots for restarts", toggle, "On: an update restart waits only for people, not for Ultimus, the TCO7 or other server bots in a dungeon or a battle. The bots log back in by themselves after the restart.");
        ToolTip.SetTip(row, "Off: a \"when nobody is playing\" restart also waits (up to 2 hours) for a bot to come out of a dungeon, " +
            "and a countdown restart waits for bots' battles to end too.");

        return row;
    }

    private Control GameFilesTab() {
        Action(_copyGameFiles, CopyGameFilesAsync);
        Action(_readGameFiles, ReadGameFilesAsync);
        Action(_shopResearch, async () => Say(await RunGameFilesAsync(_gameFiles.ShopResearchAsync)));
        _cancelGameFiles.IsEnabled = false;
        _cancelGameFiles.Click += (_, _) => _gameFilesCancel?.Cancel();
        _gameFilesProgress.Text = GameFilesState();

        // Step 1, step 2 and how far they are share one card (they were four).
        static Control Step(string number, Control buttons, string hint) => WithHint(new DockPanel {
            Children = {
                WithDock(WithMargin(WithCenter(new TextBlock { Text = number, FontWeight = FontWeight.SemiBold, Width = 54 }), new Thickness(0, 0, 0, 8)), Dock.Left),
                buttons,
            },
        }, hint);

        return Page(
            Fold("info", "Game Files", "Read the game's data files",
                "Copies them, then makes them readable. Your Wizard101 folder is never changed.",
                Step("Step 1", new WrapPanel { Children = { Spaced(_copyGameFiles) } },
                    "Copies the game's data files into a separate folder. It asks first and shows how much room it needs. " +
                    "The next time, it only copies files the game has changed since. It never changes your Wizard101 folder."),
                Step("Step 2", new WrapPanel {
                    Children = {
                        Spaced(_readGameFiles),
                        Spaced(Action(Plain("Open key details"), OpenKeyDetailsAsync)),
                        Spaced(Action(Plain("Open game files folder"), () => Open(Directory.CreateDirectory(_gameFiles.Folder).FullName))),
                    },
                }, "Reads the copy and writes everything into readable files: quests, badges, triggers, pets, creatures, items, " +
                   "spells, zones and the messages the game and server send. The \"Key details\" folder has the tables for running " +
                   "the game on a private server, and Overview.txt in it says what each one holds."),
                ManagerTheme.Item(new DockPanel {
                    Children = {
                        WithDock(WithCenter(_cancelGameFiles), Dock.Right),
                        WithDock(WithMargin(WithCenter(ManagerTheme.Icon("hourglass", 18, MUTED)), new Thickness(0, 0, 10, 0)), Dock.Left),
                        WithCenter(_gameFilesProgress),
                    },
                })),
            AuroriumCard());
    }

    private string GameFilesState()
        => _gameFiles.HasReadable ? $"Last read is in {_gameFiles.ReadableFolder}."
            : _gameFiles.HasCopy ? "Your files are copied. Click \"Read my copy\" next."
            : "Nothing copied yet. Start with step 1.";

    private async Task CopyGameFilesAsync() {
        var (files, bytes, free) = _gameFiles.PlanCopy();
        if (files == 0) {
            Say("Your copy is already up to date. Click \"Read my copy\" to read it.");

            return;
        }

        if (!await ConfirmAsync($"Copy {files} game files ({GameFiles.Size(bytes)}) into {_gameFiles.CopyFolder}? " +
                $"This drive has {GameFiles.Size(free)} free. Your Wizard101 folder is only read from, never changed.")) {
            return;
        }

        Say(await RunGameFilesAsync(_gameFiles.CopyAsync));
    }

    private async Task ReadGameFilesAsync() {
        Say(await RunGameFilesAsync(_gameFiles.ReadAsync));
        if (_gameFiles.HasReadable) {
            await OpenKeyDetailsAsync();
        }
    }

    private async Task<string> RunGameFilesAsync(Func<IProgress<string>, System.Threading.CancellationToken, Task<string>> work) {
        _gameFilesCancel = new System.Threading.CancellationTokenSource();
        _copyGameFiles.IsEnabled = false;
        _readGameFiles.IsEnabled = false;
        _shopResearch.IsEnabled = false;
        _cancelGameFiles.IsEnabled = true;
        try {
            var result = await work(new Progress<string>(text => _gameFilesProgress.Text = text), _gameFilesCancel.Token);
            _gameFilesProgress.Text = result;

            return result;
        }
        catch (OperationCanceledException) {
            _gameFilesProgress.Text = "Stopped. Click the same button again to carry on.";

            return "Stopped.";
        }
        finally {
            _cancelGameFiles.IsEnabled = false;
            _copyGameFiles.IsEnabled = true;
            _readGameFiles.IsEnabled = true;
            _shopResearch.IsEnabled = true;
            _gameFilesCancel.Dispose();
            _gameFilesCancel = null;
        }
    }

    private Task OpenKeyDetailsAsync() {
        if (!_gameFiles.HasReadable) {
            Say("There is nothing to open yet. Copy your game files, then click \"Read my copy\".");

            return Task.CompletedTask;
        }

        return Open(_gameFiles.KeyDetailsFolder);
    }

    // Position: where each wizard on this server stands, from the logs/positions.txt file the server writes.
    private readonly DispatcherTimer _positionTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly TextBox _positionBox = new() {
        IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, FontFamily = MONO, MinHeight = 70,
        Text = "Walk around in the game to see your position here.",
    };
    private string _firstPositionXyz = "";
    private string _firstPositionRaw = "";

    private string PositionFile => Path.Combine(_manager.LogFolder, ServerManager.POSITIONS_FILE);

    // Read twice a second away from the window, so a slow disk never makes it skip.
    private bool _positionReading;

    private void RefreshPosition() => _ = RefreshPositionAsync();

    private async Task RefreshPositionAsync() {
        // Leave the text alone while it is being selected, so a copy is not cut short.
        if (_positionBox.IsFocused || _positionReading) {
            return;
        }

        string[] lines;
        _positionReading = true;
        try {
            var file = PositionFile;
            lines = await Task.Run(() => File.Exists(file) ? File.ReadAllLines(file) : []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return;
        }
        finally {
            _positionReading = false;
        }

        if (_positionBox.IsFocused) {
            return;
        }

        // The wizard whose game runs on this PC comes first, so the copy buttons use the host's own position.
        lines = lines.OrderBy(line => line.EndsWith("\tlocal", StringComparison.Ordinal) ? 0 : 1).ToArray();
        var shown = new List<string>();
        _firstPositionXyz = "";
        _firstPositionRaw = "";
        foreach (var line in lines) {
            var parts = line.Split('\t');
            if (parts.Length < 7) {
                continue;
            }

            // The game only sends which way the wizard faces: Rotation is that in radians (as the game files store it),
            // Angle the same in degrees. Wizards are always drawn at size 1, so Width is 1.
            var radians = float.TryParse(parts[5], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var r) ? r : 0;
            var rotation = radians.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            var angle = (radians * 180 / MathF.PI % 360).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
            const string WIDTH = "1";
            if (_firstPositionXyz.Length == 0) {
                _firstPositionXyz = $"{parts[2]}, {parts[3]}, {parts[4]}";
                _firstPositionRaw = $"{rotation}, {angle}, {WIDTH}";
            }

            shown.Add($"{parts[0]}  |  {parts[1]}  |  X {parts[2]}  Y {parts[3]}  Z {parts[4]}  |  Rotation {rotation}  Angle {angle}°  Width {WIDTH}  |  {parts[6]}");
        }

        var text = shown.Count > 0 ? string.Join(Environment.NewLine, shown) : "Walk around in the game to see your position here.";
        if (_positionBox.Text != text) {
            _positionBox.Text = text;
        }
    }

    private async Task CopyPositionAsync() {
        await RefreshPositionAsync();
        if (_firstPositionXyz.Length == 0) {
            throw new PanelException("There is no position yet. Walk around in the game first.");
        }

        await CopyAsync(_firstPositionXyz);
    }

    private async Task CopyRawAsync() {
        await RefreshPositionAsync();
        if (_firstPositionRaw.Length == 0) {
            throw new PanelException("There is no position yet. Walk around in the game first.");
        }

        await CopyAsync(_firstPositionRaw);
    }

    // Logs: the server's log and the newest log Wizard101 wrote.
    private readonly DispatcherTimer _clientLogTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly TextBox _clientLogBox = new() {
        IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontFamily = MONO, FontSize = 12.5,
        Height = 440, Text = "Play once to see the game's log here.",
    };
    private readonly TextBlock _clientLogFile = new() { Foreground = MUTED, TextWrapping = TextWrapping.Wrap };
    private string? _clientLogFolder;

    // The box shows only the newest lines; laying out the whole log every 2 seconds froze the window.
    private const int CLIENT_LOG_SHOWN_LINES = 200;
    private string _clientLogText = "";
    private bool _clientLogReading;

    private async void RefreshClientLog() {
        // Leave the text alone while it is being selected, so a copy is not cut short.
        if (_clientLogBox.IsFocused || _clientLogReading) {
            return;
        }

        GameClient.ClientLog log;
        string text;
        _clientLogReading = true;
        try {
            var folder = _manager.InstallFolder;
            var words = SearchText.Words(_clientLogSearch.Text);
            (log, text) = await Task.Run(() => {
                var read = GameClient.ReadClientLog(folder);
                var lines = read.File is null ? Array.Empty<string>() : read.Text.Split('\n');
                if (words.Length > 0) {
                    lines = [.. lines.Where(l => words.All(SearchText.Normalize(l).Contains))];
                    if (read.File is not null && lines.Length == 0) {
                        return (read, "No line of the game log has every word of the search.");
                    }
                }

                return (read, read.File is null ? "Play once to see the game's log here."
                    : string.Join("\n", lines.Length > CLIENT_LOG_SHOWN_LINES ? lines[^CLIENT_LOG_SHOWN_LINES..] : lines));
            });
        }
        catch (Exception) {
            return;
        }
        finally {
            _clientLogReading = false;
        }

        _clientLogFolder = log.File is null ? null : Path.GetDirectoryName(log.File);
        _clientLogFile.Text = log.File is null ? log.Reason ?? "" : $"From {log.File} (newest {CLIENT_LOG_SHOWN_LINES} lines; Copy all copies more)";
        _clientLogText = log.File is null ? "" : log.Text;
        if (_clientLogBox.IsFocused) {
            return;
        }

        if (_clientLogBox.Text != text) {
            _clientLogBox.Text = text;
            _clientLogBox.CaretIndex = text.Length;
        }
    }

    private Control LogsTab() {
        _clientLogTimer.Tick += (_, _) => RefreshClientLog();
        WhenFiltersChange(RefreshLog, _logSearch, _logLevel, _logRepeated);
        WhenFiltersChange(RefreshClientLog, _clientLogSearch);

        // Both logs start folded shut: click a log's title to show it.
        return Page(
            AhziaelLogsCard(),
            CrashLogsCard(),
            Shut(Fold("server", "Server", "Server log",
                "What the server on this computer is doing.",
                WithHint(Row(_hideDebug, _hideWarnings, _follow, _pauseLog),
                    "What the server on this computer is doing. The same message repeated in a row shows once, with how many times it happened."),
                WithHint(_logSearch, "Shows only the lines with every word you type. Pick a kind of line to see only errors, warnings, " +
                    "information or debug lines (debug lines show here even with Hide debug lines ticked)."),
                SearchFilters(SearchFilter("Kind of line", _logLevel), SearchTick(_logRepeated)),
                LogWell(_logScroll),
                Row(Action(Plain("Copy all"), CopyLogAsync), Action(Plain("Save log to desktop"), SaveLogAsync)))),
            BazaarBotLogCard(),
            KioskBotLogCard(),
            BotPlayersLogCard(),
            Shut(Fold("log", "Logs", "Game log",
                "The newest log Wizard101 wrote, updated every 2 seconds.",
                _clientLogFile,
                _clientLogSearch,
                LogWell(_clientLogBox),
                Row(Action(Plain("Copy all"), () => CopyAsync(_clientLogText.Length > 0 ? _clientLogText : _clientLogBox.Text ?? "")),
                    Action(Plain("Save game log to desktop"), SaveClientLogAsync),
                    Action(Plain("Check game downloads"), CheckGameDownloadsAsync),
                    Action(Plain("Open game log folder"), () => _clientLogFolder is null
                        ? throw new PanelException("Wizard101 has not written a log yet. Play once, then look again.")
                        : Open(_clientLogFolder))))));
    }

    private readonly TextBox _commandBox = new() { Watermark = "A command, such as .elixir50 or .lookup fire cat" };

    private readonly ComboBox _commandHistory = new() { PlaceholderText = "Previous commands", Width = 220 };

    private Control CommandCard() {
        void RefreshHistory() {
            _commandHistory.SelectedIndex = -1;
            _commandHistory.ItemsSource = _manager.CommandHistory();
        }

        async Task SendAsync() {
            var command = _commandBox.Text ?? "";
            _manager.SendCommand(command);
            _commandBox.Text = "";
            RefreshHistory();
            Say($"Sent {command.Trim()} to your game. The answer shows in the game's chat.");
            await Task.CompletedTask;
        }

        // Picking a previous command puts it in the box, ready to run again or change.
        RefreshHistory();
        _commandHistory.SelectionChanged += (_, _) => {
            if (_commandHistory.SelectedItem is string picked) {
                _commandBox.Text = picked;
                _commandBox.CaretIndex = picked.Length;
                _commandBox.Focus();
            }
        };

        var send = Action(Primary("Run in my game"), SendAsync);
        _commandBox.KeyDown += async (_, e) => {
            if (e.Key == Avalonia.Input.Key.Enter) {
                e.Handled = true;
                await Guard(SendAsync);
            }
        };

        return Fold("terminal", "Commands", "Run a command",
            "Runs a command as your wizard, the same as typing it in chat.",
            MissingNote("the app can't run commands in its game. Type them in the game's chat instead.", () => !_manager.HasCommandBox),
            WithHint(new DockPanel {
                Children = {
                    WithDock(WithMargin(send, new Thickness(8, 0, 0, 0)), Dock.Right),
                    WithDock(WithMargin(_commandHistory, new Thickness(8, 0, 0, 0)), Dock.Right),
                    _commandBox,
                },
            }, "Runs a command as the wizard playing on this PC, the same as typing it in chat. "
               + "Friends playing from other PCs are never affected. On a server that isn't on this PC, Ahziael types the command "
               + "into Wizard101's chat for you (the game comes to the front for a moment), so it works anywhere your account may use it. "
               + "The Lookup tab lists every command. "
               + "Previous commands lists the last ones you ran: pick one to run it again."));
    }

    private readonly TextBox _announcementBox = new() { Watermark = "Such as: Double XP weekend starts now!" };
    private readonly CheckBox _announceBox = new() { Content = "Box on screen", IsChecked = true };
    private readonly CheckBox _announceChat = new() { Content = "Chat line", IsChecked = true };

    /// <summary>
    /// Tells everyone playing on the server something: the game's message box in the middle of the screen, a chat line, or
    /// both.
    /// </summary>
    private Control AnnouncementCard() {
        async Task SendAsync() {
            var text = (_announcementBox.Text ?? "").Trim();
            _manager.Announce(text, _announceBox.IsChecked == true, _announceChat.IsChecked == true);
            _announcementBox.Text = "";
            Say($"Announced to everyone online: {text}");
            await Task.CompletedTask;
        }

        var send = Action(Primary("Announce"), SendAsync);
        _announcementBox.KeyDown += async (_, e) => {
            if (e.Key == Avalonia.Input.Key.Enter) {
                e.Handled = true;
                await Guard(SendAsync);
            }
        };

        return Fold("quote", "Announcements", "Send an announcement",
            "Sends a message to every player online on your server, friends included.",
            WithHint(new DockPanel {
                Children = {
                    WithDock(WithMargin(send, new Thickness(8, 0, 0, 0)), Dock.Right),
                    _announcementBox,
                },
            }, "Box on screen: the game's message box, which each player closes with OK. Chat line: \"Announcement: ...\" in the chat. "
               + "Only players online right now see it."),
            Row(_announceBox, _announceChat));
    }

    private Control PositionCard() {
        _positionTimer.Tick += (_, _) => RefreshPosition();

        // Folded shut at first: it is for placing things in custom areas, not for every visit (the timer still runs).
        return Shut(Fold("crosshair", "zone", "Position",
            "Where each wizard on your server is standing, updated live.",
            _positionBox,
            WithHint(Row(Action(Primary("Copy X, Y, Z"), CopyPositionAsync), Action(Plain("Copy Rotation, Angle, Width"), CopyRawAsync), Action(Plain("Copy all"), () => CopyAsync(_positionBox.Text ?? ""))),
                "Where each wizard on your server is standing, as X, Y and Z, updated twice a second while this tab is open. "
                + "Rotation is the way the wizard faces in radians, the way the game files store it, and Angle is the same in degrees. "
                + "Width is the wizard's size, which is always 1. "
                + "It reads what the game already tells your server; nothing is added to the game. The newest mover is on top. "
                + "Select any part of the text to copy it, or use the button. Positions are exact to about 4 units.")));
    }

    // The app's own tab (it was Tools): its updates, look, privacy and folders.
    private Control AhziaelTab() {
        return Page(
            IsRemote
                ? Fold("link", "Server", "You are on another PC's server",
                    "These tools work on this PC and its own server: Ahziael's updates, its look, its folders, and Privacy clean up. " +
                    "Clean up and the server's update and source wait until you click \"Back to my PC\".")
                : new Panel(),
            Fold("download", "Settings", "Updates",
                $"{Edition.NAME} {SelfUpdate.CurrentVersion}. Update Ahziael and What's new are at the top of the window, on every page.",
                AutoUpdateBox(),
                AutoInstallSwitch(),
                InstantUpdateSwitch(),
                IgnoreBotsForRestartSwitch()),
            Fold("sparkle", "What's New", "Look",
                "How Ahziael looks.",
                SwitchRow("Moving background", _movingBackground,
                    "The colours behind the panels drift slowly and the server light breathes. They stop while you play.")),
            IsRemote ? new Panel() : BackupsCard(),
            PrivacyCard(),
#if !HELLHOUND
            ClaudeCard(),
#endif
            Fold("folder", "Tools", "Files and folders", $"Installed in {_manager.InstallFolder}.",
                new WrapPanel {
                    Children = {
                        Spaced(Action(Plain("Open log folder"), () => Open(_manager.LogFolder))),
                        Spaced(Action(Plain("Open settings folder"), () => Open(_manager.ConfigFolder))),
                        Spaced(Action(Plain("Open install folder"), () => Open(_manager.InstallFolder))),
                        Spaced(Danger(Action(Plain("Uninstall Ahziael"), UninstallAsync))),
                    },
                }));
    }

    // ---------------------------------------------------------------------
    // Status and log
    // ---------------------------------------------------------------------

    // The 2-second check runs away from the window: finding the server's process, trying its login port (up to half a
    // second) and reading Imlight.ini once for every switch made the whole window skip each time it ran.
    private bool _refreshing;
    private bool _refreshAgain;

    private async void Refresh() {
        if (_refreshing) {
            _refreshAgain = true;

            return;
        }

        _refreshing = true;
        try {
            var manager = _manager;
            var config = manager.ConfigFile;
            var (status, ini, stamp) = await Task.Run(() => {
                var written = File.Exists(config) ? File.GetLastWriteTimeUtc(config) : DateTime.MinValue;

                return (manager.Status(), IniFile.ReadAll(config), written);
            });

            // A switch saved while it was reading: what it read is old, so read again.
            if ((File.Exists(config) ? File.GetLastWriteTimeUtc(config) : DateTime.MinValue) != stamp) {
                _refreshAgain = true;
            }
            else {
                ShowStatus(status, ini);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            // Imlight.ini is being written; the next check reads it.
        }
        finally {
            _refreshing = false;
        }

        // What the remote server said back: a lost connection, a command no wizard ran, a setting only the host may change.
        if (RemoteSession.Current?.TakeNotice() is { } notice) {
            Say(notice);
        }

        // A command Ahziael could not type into the game (GameInput).
        if (GameInput.TakeProblem() is { } problem) {
            Say(problem, isError: true);
        }

        RefreshLog();
        if (_refreshAgain) {
            _refreshAgain = false;
            Dispatcher.UIThread.Post(Refresh, DispatcherPriority.Background);
        }
    }

    private void ShowStatus(ServerStatus status, Dictionary<(string Section, string Key), string> ini) {
        bool Has(string section, string key) => ini.ContainsKey((section, key));
        bool Switch(string section, string key) => ini.TryGetValue((section, key), out var value) && value.Equals("true", StringComparison.OrdinalIgnoreCase);
        _dot.Background = status.Ready ? GOOD : status.Running ? WARN : MUTED;
        _statusText.Text = status.Ready ? "Running, ready for players" : status.Running ? "Starting…" : "Stopped";
        if (RemoteSession.Current is { } remote) {
            _dot.Background = remote.Connected ? GOOD : WARN;
            _statusText.Text = remote.Connected ? $"{remote.Label}: {remote.Players} online" : $"Reconnecting to {remote.Label}…";
        }

        ManagerTheme.PaintBadge(_statusBadge, _statusText, _dot.Background);
        ShowHomeStatus(status);
#if !HELLHOUND
        TickServerRestart(status.Running);
#endif
        TickHiveMind(status);
        _startButton.IsEnabled = !status.Running && !IsRemote;
        _stopButton.IsEnabled = status.Running && !IsRemote;
        _restartButton.IsEnabled = status.Running && !IsRemote;
        _playButton.IsEnabled = status.ClientFound;
        if (!status.ClientFound) {
            _playHelp.Text = "Wizard101 could not be found. Click \"Update Ahziael\" at the top of the app once.";
        }

        _randomizerCard.IsVisible = status.Randomizer is not null;
        _updatingRandomizer = true;
        _randomizer.IsChecked = status.Randomizer == true;
        _dieDeleteCard.IsVisible = status.DieDelete is not null;
        _modesCard.IsVisible = _randomizerCard.IsVisible || _dieDeleteCard.IsVisible;
        _dieDelete.IsChecked = status.DieDelete == true;
        _trainersCard.IsVisible = Has("Trainers", "FreeTraining");
        foreach (var (key, _, toggle) in _trainerSwitches) {
            toggle.IsChecked = Switch("Trainers", key);
        }

        _battleCard.IsVisible = Has("Battle", "ManaOnFizzle");
        foreach (var note in _rulesWaitNotes) {
            note.IsVisible = !_modesCard.IsVisible && !_trainersCard.IsVisible && !_battleCard.IsVisible;
        }

        ShowTamedDropsSwitch(Has("TamedDrops", "Enabled"), Switch("TamedDrops", "Enabled"));
        foreach (var (section, key, _, toggle) in _battleSwitches) {
            toggle.IsChecked = Switch(section, key);
            toggle.IsEnabled = Has(section, key);
        }

        _maxMonsters.IsEnabled = Has("Battle", "MaxMonsters");
        _maxMonsters.SelectedIndex = int.TryParse(ini.GetValueOrDefault(("Battle", "MaxMonsters")), out var maxMonsters)
            && maxMonsters is >= 1 and <= 4 ? maxMonsters : 0;
        _engageReach.IsEnabled = Has("Battle", "EngageReach");
        var reach = int.TryParse(ini.GetValueOrDefault(("Battle", "EngageReach")), out var r) ? r : 175;
        _engageReach.SelectedIndex = Array.IndexOf(s_engageReaches,
            s_engageReaches.OrderBy(x => Math.Abs((x == 0 ? 350 : x) - (reach <= 0 ? 350 : reach))).First());
        ShowRewrittenSliders(ini);
        _noAggro.IsEnabled = Has("Battle", "NoAggroSeconds");
        var noAggro = int.TryParse(ini.GetValueOrDefault(("Battle", "NoAggroSeconds")), out var na) ? na : 12;
        _noAggro.SelectedIndex = Array.IndexOf(s_noAggroSeconds, s_noAggroSeconds.OrderBy(x => Math.Abs(x - noAggro)).First());
        ShowCreateOnLogin(ini);
        ShowOverlayRule(ini);
        ShowTrainingPoints(ini);

        _updatingRandomizer = false;
    }

    // One shown line of the server log.
    private sealed record LogRow(string Text, IBrush Brush);

    // The log is read away from the window, only while the Logs tab shows, and only when the file has changed; the
    // lines already on screen are kept and only new ones are added (redrawing all 400 every 2 seconds made it skip).
    private (string? File, long Length, DateTime Written, bool HideDebug, bool HideWarnings, string Filter) _logReadFrom;
    private bool _logTabShown;
    private bool _logReading;
    private bool _logAgain;

    private async void RefreshLog() {
        // Paused: keep what is on screen so it can be read or copied.
        if (_pauseLog.IsChecked == true || !_logTabShown) {
            return;
        }

        if (_logReading) {
            _logAgain = true;

            return;
        }

        var manager = _manager;
        var hideDebug = _hideDebug.IsChecked == true;
        var hideWarnings = _hideWarnings.IsChecked == true;
        var words = SearchText.Words(_logSearch.Text);
        var level = _logLevel.SelectedIndex;
        var repeated = _logRepeated.IsChecked == true;
        var filter = $"{string.Join(' ', words)}|{level}|{repeated}";
        var last = _logReadFrom;
        _logReading = true;
        try {
            var (from, raw, rows) = await Task.Run(() => {
                // The true size and time, read from the open file: the folder listing's can be hours old while the
                // server holds its log open, which left this page stuck on old lines.
                var (file, length, written) = manager.NewestLogFileNow();
                var stamp = (file?.FullName, length, written, hideDebug, hideWarnings, filter);
                if (stamp == last) {
                    return (stamp, -1, (List<LogRow>?) null);
                }

                var lines = manager.ReadLog(file);
                var shown = lines
                    // A level picked in the filter shows those lines even when the ticks above hide them.
                    .Where(line => (level > 0 || !((hideDebug && line.Level is "DBG" or "VRB") || (hideWarnings && line.Level == "WRN")))
                                   && level switch {
                                       1 => line.Level is "ERR" or "FTL",
                                       2 => line.Level == "WRN",
                                       3 => line.Level is "WRN" or "ERR" or "FTL",
                                       4 => line.Level == "INF",
                                       5 => line.Level is "DBG" or "VRB",
                                       _ => true,
                                   }
                                   && (!repeated || line.Count > 1)
                                   && (words.Length == 0 || words.All(SearchText.Normalize(line.Text).Contains)))
                    .Select(line => new LogRow(line.Count > 1 ? $"{line.Text}   ×{line.Count}" : line.Text, line.Level switch {
                        "WRN" => WARN,
                        "ERR" or "FTL" => BAD,
                        "DBG" or "VRB" => MUTED,
                        _ => LOG_TEXT,
                    }))
                    .ToList();

                return (stamp, lines.Count, shown);
            });
            if (rows is not null && _pauseLog.IsChecked != true) {
                _logReadFrom = from;
                UiTiming.Measure("show server log", () => ShowLog(raw, rows));
            }
        }
        catch (Exception) {
            // Being rotated or written; the next check reads it.
        }
        finally {
            _logReading = false;
        }

        if (_logAgain) {
            _logAgain = false;
            RefreshLog();
        }
    }

    private void ShowLog(int raw, List<LogRow> rows) {
        var atBottom = _logScroll.Offset.Y + _logScroll.Viewport.Height >= _logScroll.Extent.Height - 30;
        _shownLog = rows.Select(row => row.Text).ToList();
        _logEmpty.IsVisible = raw == 0;
        if (raw == 0) {
            _logRows.Clear();

            return;
        }

        // The lines on screen that are still in the log's end: drop the oldest ones above them, update the last one
        // (its ×count can grow) and add the new ones under it.
        var start = 0;
        for (; start < _logRows.Count - 1; start++) {
            var kept = _logRows.Count - 1 - start;
            if (kept > rows.Count) {
                continue;
            }

            var same = true;
            for (var i = 0; i < kept && same; i++) {
                same = _logRows[start + i] == rows[i];
            }

            if (same) {
                break;
            }
        }

        if (_logRows.Count == 0 || start > 50) {
            // Mostly new (the first read, a filter changed): one new list instead of hundreds of changes.
            _logRows = new System.Collections.ObjectModel.ObservableCollection<LogRow>(rows);
            _logLines.ItemsSource = _logRows;
        }
        else {
            for (var i = 0; i < start; i++) {
                _logRows.RemoveAt(0);
            }

            for (var i = 0; i < rows.Count; i++) {
                if (i >= _logRows.Count) {
                    _logRows.Add(rows[i]);
                }
                else if (_logRows[i] != rows[i]) {
                    _logRows[i] = rows[i];
                }
            }

            while (_logRows.Count > rows.Count) {
                _logRows.RemoveAt(_logRows.Count - 1);
            }
        }

        if (_follow.IsChecked == true && atBottom) {
            Dispatcher.UIThread.Post(() => _logScroll.ScrollToEnd(), DispatcherPriority.Background);
        }
    }

    private async Task SetRandomizerAsync(bool on) {
        var restart = _manager.SaveSettings([new Setting("Randomizer", "Enabled", on ? "true" : "false", "")]);
        _settings = [];
        Say($"Randomizer mode is now {(on ? "on" : "off")}.");
        if (restart && await ConfirmAsync($"Randomizer mode is now {(on ? "on" : "off")}. Restart the server now to use it?")) {
            Say(await _manager.RestartServerAsync());
        }
    }

    private Task SetTrainerSwitchAsync(string key, string name, bool on) => SetSwitchAsync("Trainers", key, name, on);

    private async Task SetSwitchAsync(string section, string key, string name, bool on) {
        var restart = _manager.SaveSettings([new Setting(section, key, on ? "true" : "false", "")]);
        _settings = [];
        Say($"{name} is now {(on ? "on" : "off")}.");
        if (restart && await ConfirmAsync($"{name} is now {(on ? "on" : "off")}. Restart the server now to use it?")) {
            Say(await _manager.RestartServerAsync());
        }
    }

    private Task SetNoAggroSecondsAsync(int seconds) {
        if (!_manager.HasSetting("Battle", "NoAggroSeconds") || _manager.GetSetting("Battle", "NoAggroSeconds") == seconds.ToString()) {
            return Task.CompletedTask;
        }

        _manager.SaveSettings([new Setting("Battle", "NoAggroSeconds", seconds.ToString(), "")]);
        _settings = [];
        Say(seconds == 0 ? "Monsters can start a new battle right after you win. It applies right away."
            : $"Monsters now leave you alone for {seconds} seconds after you win a battle. It applies right away.");

        return Task.CompletedTask;
    }

    private Task SetEngageReachAsync(int reach) {
        if (!_manager.HasSetting("Battle", "EngageReach") || _manager.GetSetting("Battle", "EngageReach") == reach.ToString()) {
            return Task.CompletedTask;
        }

        _manager.SaveSettings([new Setting("Battle", "EngageReach", reach.ToString(), "")]);
        _settings = [];
        Say(reach == 0 ? "Walking into a monster now uses the game files' reach (350, very far). It applies right away."
            : $"Walking within {reach} of a monster now starts a battle. It applies right away.");

        return Task.CompletedTask;
    }

    private Task SetMaxMonstersAsync(int most) {
        if (!_manager.HasSetting("Battle", "MaxMonsters") || _manager.GetSetting("Battle", "MaxMonsters") == most.ToString()) {
            return Task.CompletedTask;
        }

        _manager.SaveSettings([new Setting("Battle", "MaxMonsters", most.ToString(), "")]);
        _settings = [];
        Say(most == 0 ? "Most monsters in a battle is off: the normal rule (wizards + 1, up to 4) is back. It applies right away."
            : $"A battle now holds at most {most} monster{(most == 1 ? "" : "s")}. It applies right away.");

        return Task.CompletedTask;
    }

    private async Task SetDieDeleteAsync(bool on) {
        if (on && !await ConfirmAsync("Turn on Die = Delete? From now on, any wizard on this server that dies in battle " +
                "and is still dead when the battle ends is deleted for good. It can't be undone.")) {
            _updatingRandomizer = true;
            _dieDelete.IsChecked = false;
            _updatingRandomizer = false;

            return;
        }

        var restart = _manager.SaveSettings([new Setting("Die Delete", "Enabled", on ? "true" : "false", "")]);
        _settings = [];
        Say($"Die = Delete mode is now {(on ? "on" : "off")}.");
        if (restart && await ConfirmAsync($"Die = Delete mode is now {(on ? "on" : "off")}. Restart the server now to use it?")) {
            Say(await _manager.RestartServerAsync());
        }
    }

    // ---------------------------------------------------------------------
    // Play
    // ---------------------------------------------------------------------

    private async Task LoadPlayAsync() {
        RenderServers();
        // Looked up online only once friends were let in (Ahziael tab > Privacy): opening the Play tab sends nothing anywhere.
        if (FriendAccess.WasTurnedOn(_manager.InstallFolder)) {
            _publicIp ??= await FriendAccess.PublicIpAsync();
        }

        ShowFriendAddress();
    }

    private void RenderServers() {
        _serverRows.Children.Clear();
        var servers = GameClient.LoadServers(_manager.InstallFolder);
        if (servers.Count == 0) {
            _serverRows.Children.Add(Sub("No other servers saved yet."));

            return;
        }

        foreach (var server in servers) {
            // A server saved without a name is named after its address, so the name is dotted out with it.
            string[] secrets = [server.Host, server.Port.ToString()];
            var hidden = HideIn(server.Name, secrets);
            var label = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
            var shown = false;
            void ShowLabel() => label.Text = shown
                ? $"{server.Name}    {server.Host}:{server.Port}"
                : $"{hidden}    {Reveal(server.Host, false)}:{Reveal(server.Port.ToString(), false)}";
            ShowLabel();
            var toggle = Plain("Show");
            toggle.Click += (_, _) => {
                shown = !shown;
                toggle.Content = ManagerTheme.ButtonContent(shown ? "Hide" : "Show");
                ShowLabel();
            };

            _serverRows.Children.Add(new DockPanel {
                Children = {
                    WithDock(Row(
                        toggle,
                        Action(Primary("Play"), async () => {
                            await GameClient.LaunchAsync(_manager.InstallFolder, server.Host, server.Port);
                            var folder = _manager.InstallFolder;
                            var warning = await Task.Run(() => GameDownloadCheck.PlayWarning(folder));
                            Say(warning is null ? $"Starting Wizard101 on {hidden}." : $"Starting Wizard101 on {hidden}. {warning}");
                        }),
                        Danger(Action(Plain("Remove"), async () => {
                            if (await ConfirmAsync($"Remove {hidden}?")) {
                                GameClient.RemoveServer(_manager.InstallFolder, server.Name);
                                RenderServers();
                                Say($"{hidden} was removed.");
                            }
                        }))), Dock.Right),
                    label,
                },
            });
        }
    }

    private async Task SaveServerAsync() {
        var port = int.TryParse(_newServerPort.Text, out var parsed) ? parsed : 0;
        var saved = await GameClient.AddServerAsync(_manager.InstallFolder, _newServerName.Text ?? "", _newServerHost.Text ?? "", port);
        _newServerName.Text = _newServerHost.Text = _newServerPort.Text = "";
        RenderServers();
        Say($"{HideIn(saved.Name, [saved.Host, saved.Port.ToString()])} was saved.");
    }

    // ---------------------------------------------------------------------
    // Lookup
    // ---------------------------------------------------------------------

    private async Task LoadLookupAsync() {
        var folder = _manager.IdLookupFolder;
        var changed = new[] { "ids.csv", "zones.txt", "quests.csv", "bundles.csv" }
            .Select(name => Path.Combine(folder, name))
            .Where(File.Exists)
            .Select(File.GetLastWriteTimeUtc)
            .DefaultIfEmpty(DateTime.MinValue)
            .Max();
        if (_lookup is not null && changed <= _lookupLoadedFrom) {
            return;
        }

        _lookupCount.Text = "Loading…";
        try {
            var zoneDetails = Path.Combine(_manager.ExtraFolder, "Zones", "zone-details.json");
            _lookup = await Task.Run(() => Lookup.Load(folder, zoneDetails));
            _lookupLoadedFrom = changed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            _lookup = Lookup.Load("");
        }

        _lookupFiltersFilled = false;
        RenderLookup();
    }

    private void RenderLookup() {
        if (SpellMode) {
            RenderSpells();

            return;
        }

        if (_lookup is null) {
            return;
        }

        const int MAX = 300;
        FillLookupFilters(_lookup);
        var kind = _lookupKind.SelectedItem as string ?? Lookup.EVERYTHING;
        var query = _lookupSearch.Text ?? "";
        var school = FilterPick(_lookupSchool);
        var who = FilterPick(_lookupWho);
        var madeFor = _lookupMadeFor.SelectedIndex;
        var hasCommand = _lookupHasCommand.IsChecked == true;
        var favorites = Favorites(FAV_LOOKUP);
        var favoritesOnly = _lookupFavoritesOnly.IsChecked == true;
        var areas = kind == Lookup.TELEPORT_AREA;
        var world = areas ? FilterPick(_lookupWorld) : null;
        var area = areas ? FilterPick(_lookupArea) : null;
        var access = areas ? FilterPick(_lookupAccess) : null;
        var hideOld = areas && _lookupHideOld.IsChecked == true;
        var levels = _lookupLevelMin.Value is not null || _lookupLevelMax.Value is not null;
        var ids = _lookupIdMin.Value is not null || _lookupIdMax.Value is not null;
        bool Filter(LookupEntry e) => (school is null || e.School.Equals(school, StringComparison.OrdinalIgnoreCase))
                                      && (!levels || (e.Level > 0 && InFilterRange(e.Level, _lookupLevelMin, _lookupLevelMax)))
                                      && (!ids || (e.Number > 0 && InFilterRange(e.Number, _lookupIdMin, _lookupIdMax)))
                                      && (who is null || e.Who == who)
                                      && (madeFor == 0 || (e.Kind == "Command" && e.Custom == (madeFor == 1)))
                                      && (!hasCommand || e.Typed is not null)
                                      && (world is null || e.World == world)
                                      && (area is null || e.Area == area)
                                      && (access is null || e.Access == access)
                                      && (!hideOld || !e.OldOrTest)
                                      && (!favoritesOnly || favorites.Contains(LookupKey(e)));
        var filtered = school is not null || who is not null || madeFor > 0 || hasCommand || levels || ids
                       || world is not null || area is not null || access is not null || hideOld || favoritesOnly;
        var results = _lookup.Search(kind, query, MAX, out var total, filtered ? Filter : null, _lookupSort.SelectedItem as string ?? Lookup.SORT_BEST,
            favorites.Count > 0 ? e => favorites.Contains(LookupKey(e)) : null);
        _lookupResults.ItemsSource = results;

        var count = total == 0 ? favoritesOnly ? "None of your favorites match. Star a row to make it a favorite, or clear \"Only my favorites\"."
                : "Nothing matches. Clear the search or set the filters back to Any."
            : total > MAX ? $"{total:N0} matches. Showing the first {MAX}; add words or filters to narrow it down."
            : total == 1 ? "1 match." : $"{total:N0} matches.";
        _lookupCount.Text = _lookup.Missing is null ? count : $"{count} {_lookup.Missing}";
    }

    private bool _lookupFiltersFilled;

    /// <summary>The Lookup filters' choices, from the lists the server wrote.</summary>
    private void FillLookupFilters(Lookup lookup) {
        if (_lookupFiltersFilled) {
            return;
        }

        _lookupFiltersFilled = true;
        string[] mainSchools = ["Fire", "Ice", "Storm", "Myth", "Life", "Death", "Balance", "Star", "Sun", "Moon", "Shadow"];
        FillFilterCombo(_lookupSchool, lookup.Entries.Select(e => e.School).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => Array.IndexOf(mainSchools, s) is var i and >= 0 ? i : 100).ThenBy(s => s, StringComparer.OrdinalIgnoreCase));
        FillFilterCombo(_lookupWho, Lookup.COMMANDS.Select(c => c.Who).Distinct());
        var areas = lookup.Entries.Where(e => e.Kind == Lookup.TELEPORT_AREA).ToList();
        FillFilterCombo(_lookupWorld, areas.Select(e => e.World).GroupBy(w => w).OrderByDescending(g => g.Count()).Select(g => g.Key));
        FillFilterCombo(_lookupArea, areas.Select(e => e.Area).OrderBy(a => a, StringComparer.OrdinalIgnoreCase));
        FillFilterCombo(_lookupAccess, areas.Select(e => e.Access).OrderBy(a => a, StringComparer.OrdinalIgnoreCase));
    }

    private Control LookupRow(LookupEntry entry) {
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        if (entry.Kind == "Bundle" && entry.Typed is not null) {
            // Runs.bundle for the wizard playing on this PC.
            buttons.Children.Add(Action(Plain("Send to my gifts"), () => {
                _manager.SendCommand(entry.Typed);
                Say($"Sent {entry.Name} to your gifts. Click the gift button in the game to claim it.");

                return Task.CompletedTask;
            }));
        }

        if (entry.Kind == Lookup.TELEPORT_AREA && entry.Zone.Length > 0) {
            // Runs .tp for the wizard playing on this PC.
            buttons.Children.Add(Action(Primary("Teleport"), () => {
                _manager.SendCommand($".tp {entry.Zone}");
                Say($"Teleporting to {entry.Name} ({entry.Zone}). The game's chat says if it worked; log in first.");

                return Task.CompletedTask;
            }));
        }

        if (entry.Typed is not null) {
            buttons.Children.Add(Action(Plain("Copy command"), () => CopyAsync(entry.Typed)));
        }

        if (entry.Id.Length > 0) {
            buttons.Children.Add(Action(Plain("Copy ID"), () => CopyAsync(entry.Id)));
        }

        var details = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 12, 0) };
        details.Children.Add(new StackPanel {
            Orientation = Orientation.Horizontal, Spacing = 10,
            Children = {
                new SelectableTextBlock { Text = entry.Name, FontWeight = FontWeight.SemiBold, FontSize = 15 },
                WithCenter(new TextBlock {
                    Text = string.Join("  ·  ", new[] { entry.Kind, entry.Id.Length > 0 ? $"ID {entry.Id}" : "", entry.Detail }.Where(t => t.Length > 0)),
                    Foreground = MUTED,
                }),
            },
        });
        if (entry.Typed is not null) {
            details.Children.Add(new SelectableTextBlock { Text = entry.Typed, FontFamily = MONO, Foreground = GOOD });
        }

        if (entry.Help.Length > 0) {
            details.Children.Add(Sub(entry.Help));
        }

        return new Border {
            Padding = new Thickness(4, 6),
            BorderBrush = LINE,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = new DockPanel { Children = { WithDock(FavoriteStar(FAV_LOOKUP, LookupKey(entry)), Dock.Left), WithDock(buttons, Dock.Right), details } },
        };
    }

    /// <summary>What a Lookup row's favorite is saved as: its kind and ID, or for a command (no ID) its text.</summary>
    private static string LookupKey(LookupEntry entry) => $"{entry.Kind}|{(entry.Id.Length > 0 ? entry.Id : entry.Typed ?? entry.Name)}";

    private async Task CopyLogAsync() {
        if (_shownLog.Count == 0) {
            throw new PanelException("There is no log to copy yet.");
        }

        var clipboard = GetTopLevel(this)?.Clipboard ?? throw new PanelException("The clipboard is not available.");
        await clipboard.SetTextAsync(string.Join(Environment.NewLine, _shownLog));
        Say($"Copied {_shownLog.Count} log lines. Paste them with Ctrl+V.");
    }

    /// <summary>
    /// The logs folder: Ahziael's errors and the server's crash reports in one place, and one zip with everything a
    /// tester sends in.
    /// </summary>
    private Control CrashLogsCard() => Fold("info", "Server", "Crash and error logs",
        "Ahziael and the server write every crash and error here by themselves.",
        Sub("When something goes wrong (Ahziael shows an error, or the server stops by itself), it is written down in the logs " +
            "folder. To send it in, click Make a zip to send: one zip lands on your desktop with Ahziael's errors, the server's " +
            "crash reports, the server logs of the last 3 days, the setup log and Aurorium's logs. Windows user names and internet " +
            "addresses are blanked out first. Drag the zip into the chat to send it."),
        Row(Action(Primary("Make a zip to send"), MakeLogsZipAsync),
            Action(Plain("Open logs folder"), () => {
                var folder = AppLogs.Folder(_manager.InstallFolder);
                Directory.CreateDirectory(folder);

                return Open(folder);
            })));

    private async Task MakeLogsZipAsync() {
        var install = _manager.InstallFolder;
        var logs = _manager.LogFolder;
        var zip = await Task.Run(() => AppLogs.MakeZip(install, logs));
        Say($"Saved \"{Path.GetFileName(zip)}\" on your desktop. Drag it into the chat to send it.");
    }

    private Task SaveLogAsync() {
        var path = _manager.SaveLogToDesktop();
        Say($"Saved the whole log to your desktop as \"{Path.GetFileName(path)}\". Drag it into the chat to send it.");

        return Task.CompletedTask;
    }

    /// <summary>
    /// Why wizards may show as a floating head and hands, or characters stay unseen: Wizard101 downloads clothing and
    /// creatures from KingsIsle while it plays, and something stops it. See <see cref="GameDownloadCheck"/>.
    /// </summary>
    private async Task CheckGameDownloadsAsync() {
        var folder = _manager.InstallFolder;
        var problems = await Task.Run(() => GameDownloadCheck.Check(folder, true));
        if (problems.Count == 0) {
            Say("Wizard101's downloads look fine: its body and creature files are here, and its newest log shows every download finished.");

            return;
        }

        await ShowGameDownloadProblemsAsync(problems);
    }

    private async Task ShowGameDownloadProblemsAsync(List<string> problems) {
        Say(problems[0], isError: true);
        await Dialog(string.Join("\n\n", problems), null, out _).ShowDialog<bool>(this);
    }

    private async Task SaveClientLogAsync() {
        var folder = _manager.InstallFolder;
        var log = await Task.Run(() => GameClient.ReadClientLog(folder));
        if (log.File is null) {
            throw new PanelException(log.Reason ?? "Wizard101 has not written a log yet. Play once, then look again.");
        }

        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrEmpty(desktop) || !Directory.Exists(desktop)) {
            desktop = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        var target = Path.Combine(desktop, $"Wizard101 game log {DateTime.Now:yyyy-MM-dd HH-mm-ss}.txt");
        await Task.Run(() => {
            using var source = new FileStream(log.File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = File.Create(target);
            source.CopyTo(copy);
        });
        Say($"Saved the game log to your desktop as \"{Path.GetFileName(target)}\". Drag it into the chat to send it.");
    }

    /// <param name="said">What the message bar says instead of the text, for text that stays hidden (an address).</param>
    private async Task CopyAsync(string text, string? said = null) {
        var clipboard = GetTopLevel(this)?.Clipboard ?? throw new PanelException("The clipboard is not available.");
        await clipboard.SetTextAsync(text);
        var lines = text.Split('\n').Length;
        Say(said ?? (lines > 1 || text.Length > 80 ? $"Copied {lines} lines. Paste them with Ctrl+V." : $"Copied {text}"));
    }

    // ---------------------------------------------------------------------
    // Tools
    // ---------------------------------------------------------------------

    // The update that was downloaded and built in the background and waits for a restart: what it is ("Imlight 1.2.0", or
    // the server from another GitHub copy) and the program that installs it.
    private (string Name, string Path)? _readyUpdate;
    private bool _preparingUpdate;

    /// <summary>
    /// When the app opens, gets a newer Imlight ready in the background (unless turned off on the Ahziael tab), then
    /// asks to restart into it. The server keeps running meanwhile. Another GitHub copy (the Server source card) also
    /// updates when its branch has a newer commit; a folder on this PC never does by itself.
    /// </summary>
    private async Task AutoUpdateAsync() {
        if (!_manager.AutoUpdate && !_manager.InstantUpdate) {
            return;
        }

        if (await SelfUpdate.NewerReleaseAsync() is not null) {
            await PrepareUpdateAsync();

            return;
        }

        if (await _manager.Source.NewerCommitAsync(_manager.InstallFolder) is not null || ServerIsOtherVersion()) {
            await PrepareSourceUpdateAsync();
        }
    }

    /// <summary>
    /// Whether the server was built by a different Ahziael than this one, with nothing waiting to fix it: an update that
    /// got mixed up with another or stopped halfway. Building it again with this version repairs it.
    /// </summary>
    private bool ServerIsOtherVersion() {
        var folder = _manager.InstallFolder;
        if (SelfUpdate.CurrentVersion == new Version(0, 0, 0) || _manager.Source.Kind != ServerSourceKind.Default
            || SetupSteps.ServerWaits(folder) || UpdateLock.IsHeld(folder)) {
            return false;
        }

        return SetupSteps.InstallWasInterrupted(folder)
               || (SetupSteps.BuiltBy(_manager.ServerFolder) is { } built && built != SelfUpdate.CurrentVersion);
    }

    private async Task UpdateAsync() {
        if (_readyUpdate is not null) {
            await OfferRestartAsync();

            return;
        }

        if (!_preparingUpdate && ServerUpdateWaits(await Task.Run(() => InstalledCommands.IsServerRunning(_manager.InstallFolder)))) {
            await ChooseServerRestartAsync();

            return;
        }

        if (_preparingUpdate) {
            Say("The update is still downloading and building. The app asks to restart when it is ready.");

            return;
        }

        if (await Task.Run(() => UpdateLock.IsHeld(_manager.InstallFolder))) {
            Say("Another Ahziael update is still being put together on this PC (often a game patch rebuild or a second Ahziael " +
                "window). Only one runs at a time, so wait a few minutes, then click Update Ahziael again.");

            return;
        }

        if (await SelfUpdate.NewerReleaseAsync() is not null) {
            await PrepareUpdateAsync();

            return;
        }

        if (ServerIsOtherVersion()) {
            Say($"Your server was built by a different version than this Ahziael ({SelfUpdate.CurrentVersion}), usually from an " +
                "update that got mixed up or stopped halfway. It is being built again for this version in the background.");
            await PrepareSourceUpdateAsync();

            return;
        }

        var source = _manager.Source;
        if (source.Kind == ServerSourceKind.Folder) {
            Say($"You have the newest {Edition.NAME}. Your server comes from {source.Describe()}, so it only changes when you " +
                "click Rebuild from folder under Server source on the Server tab.");

            return;
        }

        if (source.Kind == ServerSourceKind.GitHub && await source.NewerCommitAsync(_manager.InstallFolder) is not null) {
            await PrepareSourceUpdateAsync();

            return;
        }

        // Nothing newer: the old way rebuilds the same version, which repairs a broken install.
        var newest = source.Kind == ServerSourceKind.GitHub
            ? $"GitHub shows nothing newer for {source.Describe()}."
            : $"You already have the newest Imlight ({SelfUpdate.CurrentVersion}).";
        if (await ConfirmAsync($"{newest} Rebuild it anyway? " +
                "The server stops, this app closes, and the update opens in its own window. Your settings, accounts and characters are kept.")) {
            _manager.RunInstaller("--update");
            Close();
        }
    }

    /// <summary>
    /// Downloads the newest release and has it build the server in the Pending folder, hidden, while everything keeps
    /// running. Then asks to restart into it.
    /// </summary>
    private async Task PrepareUpdateAsync() {
        _preparingUpdate = true;
        try {
            var whenReady = InstallsWithoutAsking ? "the app restarts into it by itself when it is ready" : "the app asks to restart when it is ready";
            Say("A new Imlight is out. It is downloading and building in the background, so keep playing. " +
                $"This can take a few minutes; {whenReady}. The update panel at the top of the window shows how far along it is.");
            _updateButton.Content = "Downloading...";
            var progress = new Progress<int>(percent => _updateButton.Content = percent >= 0 ? $"Downloading {percent}%" : "Downloading...");
            (Version Version, string Path)? download;
            // One update at a time: the download holds the lock, then the hidden build takes it over. A release that
            // comes out meanwhile waits until this one is in.
            using (var updateLock = UpdateLock.TryTake(_manager.InstallFolder, "Downloading an update")) {
                if (updateLock is null) {
                    Say("Another Ahziael update is still being put together on this PC, so this one waits. Click Update Ahziael " +
                        "again in a few minutes.");

                    return;
                }

                download = await SelfUpdate.DownloadNewerAsync(Path.Combine(_manager.InstallFolder, "Pending"), progress);
            }

            if (download is not { } got) {
                Say("The new Imlight could not be downloaded whole (or it is still being published). Check your internet connection, " +
                    "then click Update Ahziael at the top of the window in a few minutes.", true);

                return;
            }

            Say($"Imlight {got.Version} is downloaded and building in the background. Keep playing; {whenReady}.");
            await BuildPendingAsync(got.Path, $"Imlight {got.Version}", got.Version);
        }
        finally {
            _preparingUpdate = false;
            _updateButton.Content = _readyUpdate is not null ? "Restart to update" : "Update Ahziael";
        }
    }

    /// <summary>
    /// Builds the server from the Server source card's choice (another GitHub copy, or a source folder on this PC) in
    /// the Pending folder, hidden, with this version of the app. Then asks to restart into it, as a new release does.
    /// </summary>
    private async Task PrepareSourceUpdateAsync() {
        if (_readyUpdate is not null || _preparingUpdate) {
            await UpdateAsync();

            return;
        }

        var exe = Path.Combine(_manager.InstallFolder, InstalledCommands.INSTALLED_EXE);
        if (!File.Exists(exe)) {
            exe = Environment.ProcessPath ?? throw new PanelException($"{exe} is missing. Run {Edition.RELEASE_ASSET} again to repair Imlight.");
        }

        _preparingUpdate = true;
        try {
            var name = $"The server from {_manager.Source.Describe()}";
            var whenReady = InstallsWithoutAsking ? "the app restarts into it by itself when it is ready" : "the app asks to restart when it is ready";
            Say($"{name} is building in the background, so keep playing. This can take a few minutes; {whenReady}.");
            await BuildPendingAsync(exe, name);
        }
        finally {
            _preparingUpdate = false;
            _updateButton.Content = _readyUpdate is not null ? "Restart to update" : "Update Ahziael";
        }
    }

    /// <summary>
    /// Makes sure the update knows where Wizard101 is before it builds. It looks by itself first (the saved place, the
    /// running game, Steam and the usual folders on every drive), and only when that finds nothing asks the player to
    /// pick the folder. A player's update stopped with "Wizard101 was not found" before this (2026-11-04).
    /// </summary>
    private async Task<bool> FindGameForUpdateAsync() {
        var folder = _manager.InstallFolder;
        if (await Task.Run(() => GameLocator.FindAndRemember(folder)) is not null) {
            return true;
        }

        Say("The update could not find Wizard101 on this computer. Pick your Wizard101 folder in the window that opens " +
            "(the one with Bin and Data inside, often C:\\ProgramData\\KingsIsle Entertainment\\Wizard101).");
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions {
            Title = "Pick your Wizard101 folder (the one with Bin and Data inside)", AllowMultiple = false,
        });
        var pickedPath = picked.FirstOrDefault()?.TryGetLocalPath();
        if (pickedPath is not null && GameLocator.ResolveRootWad(pickedPath) is { } copyWad && GameLocator.IsDownloadCopy(copyWad)) {
            // Good enough to build the server from, but never saved as the game's place: Play needs the real one.
            Say(GameLocator.DOWNLOAD_COPY_MESSAGE + " Then click \"Update Ahziael\" again.", true);

            return GameLocator.BuildOnlyCopy(folder) is not null;
        }
        else if (pickedPath is { } path && GameLocator.ResolveRootWad(path) is { } rootWad) {
            GameLocator.Remember(folder, rootWad);
            Say($"Wizard101 is at {path}. The update carries on.");

            return true;
        }

        if (GameLocator.BuildOnlyCopy(folder) is not null) {
            // The copy on the Game Files tab is enough to build with; Play still needs the real folder.
            Say("Wizard101 is still not found, so the update builds from the copy of its game files. Click \"Update Ahziael\" " +
                "again later to pick the Wizard101 folder, or Play can't start the game.", true);

            return true;
        }

        Say((picked.Count == 0 ? "No folder was picked" : "That folder has no Data\\GameData\\Root.wad in it") +
            ", so the update waits. Click \"Update Ahziael\" at the top and pick the Wizard101 folder (the one with Bin and Data inside).", true);

        return false;
    }

    /// <summary>Runs <paramref name="program"/> --prepare-update hidden, showing how far along it is, then offers to restart into it.</summary>
    /// <param name="version">The release being built, checked against what lands in the Pending folder; null for this version.</param>
    private async Task BuildPendingAsync(string program, string name, Version? version = null) {
        if (!await FindGameForUpdateAsync()) {
            return;
        }

        var start = new ProcessStartInfo(program) {
            WorkingDirectory = _manager.InstallFolder,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("--prepare-update");
        start.ArgumentList.Add("--dir");
        start.ArgumentList.Add(_manager.InstallFolder);
        using var process = Process.Start(start)
            ?? throw new PanelException("The update could not be started.");
        _updateButton.Content = "Building...";
        var startedAt = DateTime.Now;
        process.OutputDataReceived += (_, e) => {
            // The build's own progress lines, shown under the button's "Building" so it never looks stuck.
            if (!string.IsNullOrWhiteSpace(e.Data)) {
                var line = e.Data.Trim();
                Dispatcher.UIThread.Post(() => {
                    var minutes = (int) (DateTime.Now - startedAt).TotalMinutes;
                    _updateButton.Content = $"Building... {minutes} min";
                    Say($"Building {name} in the background: {(line.Length > 140 ? line[..140] + "..." : line)}");
                });
            }
        };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        await process.WaitForExitAsync();
        if (process.ExitCode == 3) {
            // Another setup (usually the last update still installing, which makes a backup first) has the log open: not a
            // failed build.
            Say($"{name} waits: another update is still installing. Click Update Ahziael at the top in a few minutes to build it.");

            return;
        }

        if (process.ExitCode != 0) {
            Say($"{name} could not be built. The reason is in setup-log.txt in the install folder (Server page, Ahziael tab, Open install folder).", true);

            return;
        }

        // The build in the Pending folder must be the one just made, never another update's.
        var expected = version ?? SelfUpdate.CurrentVersion;
        var pendingServer = Path.Combine(_manager.InstallFolder, "Pending", "Server");
        if (Directory.Exists(pendingServer) && SetupSteps.BuiltBy(pendingServer) is { } built && built != expected) {
            Say($"{name} was replaced by another update while it built ({built}). Click Update Ahziael to get the newest one.", true);

            return;
        }

        _readyUpdate = (name, program);
        await OfferRestartAsync(InstallsWithoutAsking);
    }

    /// <summary>
    /// Restarts into the ready update after asking, or straight away when <paramref name="withoutAsking"/> (the
    /// Install updates automatically switch on the Ahziael tab). The server keeps running; ServerUpdate decides what waits for its restart.
    /// </summary>
    private async Task OfferRestartAsync(bool withoutAsking = false) {
        if (_readyUpdate is not { } update) {
            return;
        }

        if (!File.Exists(update.Path)) {
            // Removed by another Ahziael window's update; that one is the update now.
            _readyUpdate = null;
            _updateButton.Content = "Update Ahziael";
            Say("The update that was ready was replaced by another one. Click Update Ahziael to get the newest.", true);

            return;
        }

        // Restarting by itself never throws away work that isn't saved yet: it waits, and Instant Update tries again later.
        if (withoutAsking && WhyRestartWaits() is { } why) {
            LogRestartWait(update.Name, why);
            Say($"{update.Name} is ready, but Ahziael waits to restart into it because {why}. " + (_manager.InstantUpdate
                ? "It tries again every 5 minutes, or click Restart to update at the top when you're done."
                : "Click Restart to update at the top when you're done."));

            return;
        }

        var installFolder = _manager.InstallFolder;
        var running = await Task.Run(() => InstalledCommands.IsServerRunning(installFolder));
        // What the update changes in the server decides whether it has to restart (ServerUpdate): only a change to the
        // server's program does, and that waits until it is safe. Ahziael itself restarts either way.
        var pendingServer = Path.Combine(installFolder, "Pending", "Server");
        var sort = running && Directory.Exists(pendingServer) ? await Task.Run(() => ServerUpdate.Sort(pendingServer, _manager.ServerFolder)) : null;
        var serverPart = !running ? ""
            : sort is null ? " The server keeps running."
            : sort.NeedsRestart ? $" The server keeps running for now: {sort.Describe()}, and Ahziael asks when after it reopens."
            : $" The server keeps running: {sort.Describe()}.";
        if (withoutAsking) {
            Say($"{update.Name} is ready and installs by itself now.{serverPart}");
        }
        else if (!await ConfirmAsync($"{update.Name} is ready. Restart Ahziael now to use it?{serverPart}")) {
            Say($"{update.Name} is ready. Click Restart to update at the top of the window when you want to restart into it.");

            return;
        }

        var start = new ProcessStartInfo(update.Path) { WorkingDirectory = _manager.InstallFolder, UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "--apply-update", "--dir", _manager.InstallFolder, "--wait-pid", Environment.ProcessId.ToString(CultureInfo.InvariantCulture) }) {
            start.ArgumentList.Add(arg);
        }

        // The server is left running when the app closes for the update; --apply-update puts in what it can while it
        // runs, and a change to its program waits for a restart.
        ManagerApp.KeepServerRunning = running;
        Process.Start(start)?.Dispose();
        Close();
    }

    private async Task UninstallAsync() {
        if (await ConfirmAsync("Uninstall Imlight? The server stops, this app closes, and the uninstaller opens in its own window. " +
                "It first saves a backup of everything you made (and your accounts and characters) to Documents\\Ahziael backups, then " +
                "asks whether to keep your accounts and characters. Wizard101 itself is not touched.")) {
            _manager.RunInstaller("--uninstall");
            Close();
        }
    }

    // ---------------------------------------------------------------------
    // Settings
    // ---------------------------------------------------------------------

    private void LoadSettings() {
        // Each May Cast card's key gets what the card does, so it can be searched by kind.
        var read = _manager.ReadSettings();
        _petTowerSettings.Clear();
        foreach (var tower in read.Where(group => group.Section == PET_CASTING_DECKATHALON).SelectMany(group => group.Settings)) {
            _petTowerSettings[tower.Key] = tower;
        }

        _settings = read
            .Where(group => group.Section != PET_CASTING_DECKATHALON)
            .Select(group => (group.Section, group.Section != PET_CASTING ? group.Settings : PetChanceTable(group.Settings
                .Select(s => PetCastCards.Details.TryGetValue(s.Key, out var card)
                    ? s with { Help = s.Help.Length > 0 ? $"{card}\n{s.Help}" : card }
                    : s)
                .ToList())))
            .ToList();
        _pending.Clear();
        UpdateSaveBar();
        UiTiming.Measure("build settings", BuildSettings);
        RenderSettings();
    }

    // Every section and row of the Settings tab is built once (when Imlight.ini is read) and searching only shows or
    // hides them: building hundreds of rows again on every key typed froze the window for most of a second.
    private readonly List<(string Section, Section Fold, List<(Setting Setting, Control Row)> Rows)> _settingFolds = [];
    private readonly List<(Setting Setting, Control Row)> _petCastRowList = [];
    private readonly TextBlock _petCastNone = Sub("");
    private readonly DispatcherTimer _settingDelay = new() { Interval = TimeSpan.FromMilliseconds(200) };

    private void BuildSettings() {
        _settingsList.Children.Clear();
        _settingFolds.Clear();
        _petCastRowList.Clear();
        _petCastRows.Children.Clear();
        (_petCastSearch.Parent as Panel)?.Children.Remove(_petCastSearch);
        (_petCastRows.Parent as Panel)?.Children.Remove(_petCastRows);
        foreach (var (section, settings) in _settings) {
            var rows = new StackPanel();
            var list = new List<(Setting Setting, Control Row)>();
            if (section == PET_CASTING) {
                rows.Children.Add(WithMargin(_petCastSearch, new Thickness(0, 4, 0, 4)));
                rows.Children.Add(_petCastRows);
            }

            foreach (var setting in settings) {
                var row = section == PET_CASTING && setting.Key == PET_CHANCES ? PetChancesRow()
                    : section == PET_CASTING && _petTowerSettings.TryGetValue(setting.Key, out var tower) ? PetCastRow(setting, tower)
                    : SettingRow(setting);
                list.Add((setting, row));
                (section == PET_CASTING ? _petCastRows : rows).Children.Add(row);
            }

            if (section == PET_CASTING) {
                _petCastRowList.AddRange(list);
                _petCastRows.Children.Add(_petCastNone);
            }

            var (icon, accent) = SettingLook(section);
            var fold = Fold(icon, accent, section, "", rows);
            _settingFolds.Add((section, fold, list));
            _settingsList.Children.Add(fold);
        }
    }

    private void RenderSettings() {
        var query = _settingSearch.Text?.Trim() ?? "";
        FillFilterCombo(_settingSection, _settingFolds.Select(f => f.Section));
        var pickedSection = FilterPick(_settingSection);
        var kind = _settingKind.SelectedIndex;
        var unsaved = _settingUnsaved.IsChecked == true;
        var filtered = pickedSection is not null || kind > 0 || unsaved;
        bool Fits(Setting setting) {
            var value = _pending.TryGetValue((setting.Section, setting.Key), out var changed) ? changed.Value : setting.Value;
            var isSwitch = bool.TryParse(setting.Value, out _);

            return (!unsaved || _pending.ContainsKey((setting.Section, setting.Key)))
                   && kind switch {
                       1 => isSwitch,
                       2 => isSwitch && value.Equals("true", StringComparison.OrdinalIgnoreCase),
                       3 => isSwitch && value.Equals("false", StringComparison.OrdinalIgnoreCase),
                       4 => !isSwitch && double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _),
                       5 => !isSwitch && value.Trim().Length > 0 && !double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _),
                       6 => value.Trim().Length == 0,
                       _ => true,
                   };
        }

        // Its value is searched too, but not a password's or an address's.
        string ValueOf(Setting setting) => setting.Key.Contains("password", StringComparison.OrdinalIgnoreCase) || IsAddressSetting(setting.Key) ? ""
            : _pending.TryGetValue((setting.Section, setting.Key), out var changed) ? changed.Value : setting.Value;
        foreach (var (section, fold, rows) in _settingFolds) {
            var matches = 0;
            var petMatches = new List<Setting>();
            foreach (var (setting, row) in rows) {
                var match = (pickedSection is null || section == pickedSection) && Fits(setting)
                    && (query.Length == 0 || SearchText.Matches($"{section} {setting.Key} {SearchText.SplitCamel(setting.Key)} {setting.Help} {ValueOf(setting)}", query));
                matches += match ? 1 : 0;
                if (section == PET_CASTING) {
                    if (match) {
                        petMatches.Add(setting);
                    }
                }
                else {
                    row.IsVisible = match;
                }
            }

            fold.IsVisible = matches > 0;
            if (matches == 0) {
                continue;
            }

            if (section == PET_CASTING) {
                RenderPetCastRows(petMatches);
            }

            fold.SetBadge(matches == 1 ? "1 setting" : $"{matches} settings");
            fold.SetOpen(query.Length > 0 || filtered || section == "Randomizer" || (section == PET_CASTING && _petCastSearch.Text?.Trim().Length > 0));
        }
    }

    // The [PetCasting] section's own search: only its rows change, so the search box keeps its focus.
    private void RenderPetCastRows(List<Setting> settings) {
        var query = _petCastSearch.Text?.Trim() ?? "";
        var allowed = settings.ToHashSet();
        var shown = 0;
        foreach (var (setting, row) in _petCastRowList) {
            row.IsVisible = allowed.Contains(setting)
                && (query.Length == 0 || SearchText.Matches($"{setting.Key} {SearchText.SplitCamel(setting.Key)} {setting.Help}", query));
            shown += row.IsVisible ? 1 : 0;
        }

        _petCastNone.Text = $"No May Cast setting matches \"{query}\".";
        _petCastNone.IsVisible = shown == 0;
    }

    // Takes OnCast, OnDamage, OnHeal, OnPass and Deckathalon out of the [PetCasting] rows and puts one table row where
    // OnCast was. The table still saves each of them as its own key.
    private List<Setting> PetChanceTable(List<Setting> settings) {
        _petChanceSettings.Clear();
        var keys = PET_CHANCE_ROWS.Select(row => row.Key).Append(PET_DECKATHALON).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var setting in settings.Where(s => keys.Contains(s.Key))) {
            _petChanceSettings[setting.Key] = setting;
        }

        var at = settings.FindIndex(s => keys.Contains(s.Key));
        if (at < 0) {
            return settings;
        }

        var list = settings.Where(s => !keys.Contains(s.Key)).ToList();
        list.Insert(Math.Min(at, list.Count), new Setting(PET_CASTING, PET_CHANCES, "",
            "May Cast chances PvE Deckathalon OnCast OnDamage OnHeal OnPass cast damage heal pass percent"));

        return list;
    }

    // The May Cast chances as a table: what sets one off, the normal (PvE) chance, and the Deckathalon chance next to it.
    // The Deckathalon boxes are saved together as Deckathalon = cast/damage/heal/pass; an empty box uses the PvE chance.
    private Control PetChancesRow() {
        string Current(Setting setting)
            => _pending.TryGetValue((setting.Section, setting.Key), out var changed) ? changed.Value : setting.Value;

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("260,*,12,*"), Margin = new Thickness(0, 8) };
        void Add(Control control, int row, int column) {
            Grid.SetRow(control, row);
            Grid.SetColumn(control, column);
            grid.Children.Add(control);
        }

        TextBlock Head(string text) => new() { Text = text, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };

        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        Add(Head("May Cast chance (%) when you or a teammate..."), 0, 0);
        Add(Head("PvE"), 0, 1);
        _petChanceSettings.TryGetValue(PET_DECKATHALON, out var deckathalon);
        if (deckathalon is not null) {
            Add(Head("Deckathalon"), 0, 3);
        }

        // One number in Deckathalon sets all four boxes, like the server reads it.
        var parts = deckathalon is null || Current(deckathalon).Trim().Length == 0 ? [] : Current(deckathalon).Split('/', StringSplitOptions.TrimEntries);
        var towerBoxes = new List<TextBox>();
        for (var i = 0; i < PET_CHANCE_ROWS.Length; i++) {
            var (key, label) = PET_CHANCE_ROWS[i];
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            Add(new TextBlock { Text = label, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4) }, i + 1, 0);
            if (_petChanceSettings.TryGetValue(key, out var normal)) {
                var box = new TextBox { Text = Current(normal), Margin = new Thickness(0, 4) };
                box.TextChanged += (_, _) => Change(normal, box.Text ?? "");
                Add(box, i + 1, 1);
            }

            if (deckathalon is not null) {
                var tower = new TextBox { Text = parts.Length == 0 ? "" : parts[Math.Min(i, parts.Length - 1)], Watermark = "Same as PvE", Margin = new Thickness(0, 4) };
                tower.TextChanged += (_, _) => {
                    var values = towerBoxes.Select(b => b.Text?.Trim() ?? "").ToList();
                    Change(deckathalon, values.All(v => v.Length == 0) ? "" : string.Join("/", values));
                };
                towerBoxes.Add(tower);
                Add(tower, i + 1, 3);
            }
        }

        var row = new StackPanel {
            Children = {
                grid,
                Sub("Chance in percent, 0 to 100. PvE is used in every battle. Deckathalon is used only on Deckathalon floors, " +
                    "for every May Cast there that has no Deckathalon chance of its own below. 0 turns May Casts off there; " +
                    "an empty Deckathalon box uses the PvE chance."),
            },
        };

        return new Border { BorderBrush = LINE, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 0, 0, 8), Child = row };
    }

    // A May Cast card's own chances: PvE ([PetCasting] <card>) and, next to it, Deckathalon ([PetCastingDeckathalon]
    // <card>), each written as cast/damage/heal/pass. An empty Deckathalon box uses the Deckathalon chances above.
    private Control PetCastRow(Setting normal, Setting tower) {
        string Current(Setting setting)
            => _pending.TryGetValue((setting.Section, setting.Key), out var changed) ? changed.Value : setting.Value;

        var pve = new TextBox { Text = Current(normal), Watermark = "PvE: same as the chances above" };
        pve.TextChanged += (_, _) => Change(normal, pve.Text ?? "");
        var deckathalon = new TextBox { Text = Current(tower), Watermark = "Deckathalon: same as above" };
        deckathalon.TextChanged += (_, _) => Change(tower, deckathalon.Text ?? "");

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("260,*,12,*"), Margin = new Thickness(0, 8) };
        grid.Children.Add(new TextBlock { Text = normal.Key, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
        Grid.SetColumn(pve, 1);
        grid.Children.Add(pve);
        Grid.SetColumn(deckathalon, 3);
        grid.Children.Add(deckathalon);

        var row = new StackPanel { Children = { grid } };
        if (normal.Help.Length > 0) {
            row.Children.Add(Sub(normal.Help));
        }

        return new Border { BorderBrush = LINE, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 0, 0, 8), Child = row };
    }

    private Control SettingRow(Setting setting) {
        var current = _pending.TryGetValue((setting.Section, setting.Key), out var changed) ? changed.Value : setting.Value;
        Control input;
        if (bool.TryParse(setting.Value, out _)) {
            var toggle = new ToggleSwitch { IsChecked = current.Equals("true", StringComparison.OrdinalIgnoreCase), OnContent = "", OffContent = "" };
            toggle.IsCheckedChanged += (_, _) => Change(setting, toggle.IsChecked == true ? "true" : "false");
            input = toggle;
        }
        else {
            var box = new TextBox { Text = current };
            if (setting.Key.Contains("password", StringComparison.OrdinalIgnoreCase)) {
                box.PasswordChar = '•';
            }

            box.TextChanged += (_, _) => Change(setting, box.Text ?? "");
            input = box;
            if (IsAddressSetting(setting.Key)) {
                // Dotted out until shown, like the address on the Play tab; typing still works while hidden.
                box.PasswordChar = '•';
                var toggle = Plain("Show");
                toggle.Click += (_, _) => {
                    box.RevealPassword = !box.RevealPassword;
                    toggle.Content = ManagerTheme.ButtonContent(box.RevealPassword ? "Hide" : "Show");
                };
                input = new DockPanel { Children = { WithDock(WithMargin(toggle, new Thickness(8, 0, 0, 0)), Dock.Right), box } };
            }
        }

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("260,*"), Margin = new Thickness(0, 8) };
        grid.Children.Add(new TextBlock { Text = setting.Key, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
        Grid.SetColumn(input, 1);
        grid.Children.Add(input);

        var row = new StackPanel { Children = { grid } };
        if (setting.Help.Length > 0) {
            row.Children.Add(Sub(setting.Help));
        }

        return new Border { BorderBrush = LINE, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 0, 0, 8), Child = row };
    }

    /// <summary>The settings that hold an address or a port: LoginServerPort, GameServerIP, PublicAddress, the database's URL...</summary>
    private static bool IsAddressSetting(string key)
        => key.EndsWith("Port", StringComparison.OrdinalIgnoreCase) || key.EndsWith("IP", StringComparison.Ordinal)
            || key.EndsWith("Address", StringComparison.OrdinalIgnoreCase)
            || key is "PatchServerInternalUrl" or "PlayerDatabaseUrl" or "SeqSinkUrl";

    private void Change(Setting setting, string value) {
        if (value == setting.Value) {
            _pending.Remove((setting.Section, setting.Key));
        }
        else {
            _pending[(setting.Section, setting.Key)] = setting with { Value = value };
        }

        UpdateSaveBar();
    }

    private void UpdateSaveBar() {
        _saveBar.IsVisible = _pending.Count > 0;
        _saveCount.Text = $"{_pending.Count} unsaved change{(_pending.Count == 1 ? "" : "s")}";
    }

    private Task DiscardSettings() {
        _pending.Clear();
        UpdateSaveBar();
        BuildSettings();
        RenderSettings();

        return Task.CompletedTask;
    }

    private async Task SaveSettingsAsync() {
        var count = _pending.Count;
        var restart = _manager.SaveSettings(_pending.Values.ToList());
        LoadSettings();
        Refresh();
        Say($"Saved {count} setting{(count == 1 ? "" : "s")}." + (restart ? " Some of them are only read when the server starts." : " They apply right away, no restart needed."));
        if (restart && await ConfirmAsync("Restart the server now to use the new settings? Everyone playing is disconnected.")) {
            Say(await _manager.RestartServerAsync());
        }
    }

    // ---------------------------------------------------------------------
    // Accounts
    // ---------------------------------------------------------------------

    private async Task LoadAccountsAsync() {
        _accountRows.Children.Clear();
        List<AccountSummary> list;
        try {
            using var accounts = _manager.Accounts();
            list = await accounts.ListAsync();
        }
        catch (Exception ex) when (ex is AccountException or PanelException) {
            _accountsNote.Text = ex.Message;

            return;
        }

        _accountList = list;
        RenderAccounts();
    }

    /// <summary>When the account was last online: the later of its last login and its last time seen in game.</summary>
    private static DateTime? LastOnline(AccountSummary account)
        => (AccountTime(account.LastOnlineTime), AccountTime(account.LastLoginTime)) switch {
            ({ } seen, { } login) => seen > login ? seen : login,
            (var seen, var login) => seen ?? login,
        };

    private static DateTime? AccountTime(string? time)
        => time is not null && !time.StartsWith("0001", StringComparison.Ordinal) && DateTime.TryParse(time, out var parsed) ? parsed.ToLocalTime() : null;

    private void RenderAccounts() {
        _accountRows.Children.Clear();
        var list = _accountList;
        var query = _accountSearch.Text ?? "";
        var level = _accountLevel.SelectedIndex > 0 ? PlayerAccounts.AUTH_LEVELS[_accountLevel.SelectedIndex - 1] : null;
        var chat = _accountChat.SelectedIndex > 0 ? PlayerAccounts.CHAT_MODES[_accountChat.SelectedIndex - 1] : null;
        var now = DateTime.Now;
        IEnumerable<AccountSummary> shown = list.Where(a => SearchText.Matches($"{a.Username} {a.AccountId}", query)
            && (level is null || a.AuthLevel == level)
            && (chat is null || a.ChatMode == chat)
            && _accountLocked.SelectedIndex switch { 1 => !a.IsLocked, 2 => a.IsLocked, _ => true }
            && InFilterRange(a.Characters, _accountCharsMin, _accountCharsMax)
            && (LastOnline(a) is var login) && _accountLogin.SelectedIndex switch {
                1 => login?.Date == now.Date,
                2 => login > now.AddDays(-7),
                3 => login > now.AddDays(-30),
                4 => login is null || login <= now.AddDays(-30),
                5 => login is null,
                _ => true,
            });
        shown = _accountSort.SelectedIndex switch {
            1 => shown.OrderByDescending(a => IsOnlineNow(a.Username) ? DateTime.MaxValue : LastOnline(a) ?? DateTime.MinValue),
            2 => shown.OrderByDescending(a => AccountTime(a.CreationTime) ?? DateTime.MinValue),
            3 => shown.OrderByDescending(a => a.Characters),
            4 => shown.OrderByDescending(a => Array.IndexOf(PlayerAccounts.AUTH_LEVELS, a.AuthLevel)),
            _ => shown.OrderBy(a => a.Username, StringComparer.OrdinalIgnoreCase),
        };
        var rows = shown.ToList();
        _accountsNote.Text = (rows.Count == list.Count ? $"{list.Count} account{(list.Count == 1 ? "" : "s")}." : FilterCount(rows.Count, list.Count, "accounts")) +
            " Level changes apply the next time that player logs in. Chat changes count within seconds; the game's chat box " +
            "switches at their next login or zone change. To delete an account, use .account delete in game.";
        foreach (var account in rows) {
            _accountRows.Children.Add(AccountRow(account));
        }
    }

    private Control AccountRow(AccountSummary account) {
        var level = new ComboBox { ItemsSource = PlayerAccounts.AUTH_LEVELS.Select(LevelName).ToList(), Width = 170 };
        level.SelectedIndex = Math.Max(0, Array.IndexOf(PlayerAccounts.AUTH_LEVELS, account.AuthLevel));
        level.SelectionChanged += async (_, _) => {
            var chosen = PlayerAccounts.AUTH_LEVELS[Math.Max(0, level.SelectedIndex)];
            if (chosen != account.AuthLevel) {
                await Guard(async () => {
                    using var accounts = _manager.Accounts();
                    await accounts.SetAuthLevelAsync(account.Username, chosen);
                    Say($"{account.Username} is now {LevelName(chosen)}. It applies the next time they log in.");
                });
            }
        };

        // Menu chat only, text chat (only words on the game's list), or open chat (the default).
        var chat = new ComboBox { ItemsSource = PlayerAccounts.CHAT_MODES.Select(ChatModeName).ToList(), Width = 130 };
        ToolTip.SetTip(chat, "Menu chat: only the chat menu, no typing.\nText chat: typing, but any yellow or red word turns the message into \"...\".\n" +
            "Open chat: typing; red words turn the message into \"...\" unless Enforce chat whitelist is off.");
        chat.SelectedIndex = Math.Max(0, Array.IndexOf(PlayerAccounts.CHAT_MODES, account.ChatMode));
        chat.SelectionChanged += async (_, _) => {
            var chosen = PlayerAccounts.CHAT_MODES[Math.Max(0, chat.SelectedIndex)];
            if (chosen != account.ChatMode) {
                await Guard(async () => {
                    using var accounts = _manager.Accounts();
                    await accounts.SetChatModeAsync(account.Username, chosen);
                    Say($"{account.Username} now has {ChatModeName(chosen).ToLowerInvariant()}. Their typed chat follows it within seconds; " +
                        "the game's chat box changes at their next login or zone change.");
                    await LoadAccountsAsync();
                });
            }
        };

        var password = Action(Plain("New password"), async () => {
            if (await AskAsync($"New password for {account.Username}", secret: true) is { Length: > 0 } text) {
                using var accounts = _manager.Accounts();
                await accounts.SetPasswordAsync(account.Username, text);
                Say($"The password for {account.Username} was changed.");
            }
        });
        var rename = Action(Plain("Rename"), async () => {
            if (await AskAsync($"New username for {account.Username}", secret: false, account.Username) is { } text && text != account.Username) {
                using var accounts = _manager.Accounts();
                await accounts.RenameAsync(account.Username, text);
                Say($"{account.Username} is now {text.Trim()}. They log in with the new name; their characters stay with the account.");
                await LoadAccountsAsync();
            }
        });
        var lockButton = Action(Plain(account.IsLocked ? "Unlock" : "Lock"), async () => {
            if (!account.IsLocked && !await ConfirmAsync($"Lock {account.Username}? They cannot log in until unlocked.")) {
                return;
            }

            using var accounts = _manager.Accounts();
            await accounts.SetLockedAsync(account.Username, !account.IsLocked);
            Say(account.IsLocked ? $"{account.Username} can log in again." : $"{account.Username} can no longer log in.");
            await LoadAccountsAsync();
        });
        if (!account.IsLocked) {
            Danger(lockButton);
        }

        var details = new TextBlock {
            Text = $"{account.Characters} character{(account.Characters == 1 ? "" : "s")} · {LastOnlineWords(account)}" + (account.IsLocked ? " · Locked" : ""),
            Foreground = account.IsLocked ? BAD : MUTED, TextWrapping = TextWrapping.Wrap,
        };

        // Each account's id, the number the server knows it by.
        var copyId = Action(Plain("Copy ID"), () => CopyAsync(account.AccountId));
        copyId.Padding = new Thickness(6, 1);
        copyId.FontSize = 11;
        var idRow = new StackPanel {
            Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 2, 0, 0),
            Children = {
                WithCenter(new SelectableTextBlock { Text = $"ID {account.AccountId}", Foreground = MUTED, FontSize = 12 }),
                copyId,
            },
        };

        return ManagerTheme.Item(new DockPanel {
            Children = {
                WithDock(Row(level, chat, rename, password, lockButton), Dock.Right),
                WithDock(WithMargin(WithCenter(ManagerTheme.Tile("user", account.IsLocked ? BAD : ManagerTheme.Accent("Accounts"), 30)), new Thickness(0, 0, 12, 0)), Dock.Left),
                new StackPanel {
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { new TextBlock { Text = account.Username, FontWeight = FontWeight.SemiBold }, details, idRow },
                },
            },
        });
    }

    private async Task CreateAccountAsync() {
        using var accounts = _manager.Accounts();
        var username = _newUsername.Text ?? "";
        await accounts.CreateAsync(username, _newPassword.Text ?? "", PlayerAccounts.AUTH_LEVELS[Math.Max(0, _newLevel.SelectedIndex)]);
        _newUsername.Text = _newPassword.Text = "";
        Say($"Account {username} was created.");
        await LoadAccountsAsync();
    }

    private static string ChatModeName(string chatMode) => chatMode switch {
        "Filtered" => "Text chat",
        "Closed" => "Menu chat",
        _ => "Open chat",
    };

    private static string LevelName(string level) => level switch {
        "None" => "Player",
        "QualityAssurance" => "Quality assurance",
        "HallMonitor" => "Hall monitor",
        _ => level,
    };

    // ---------------------------------------------------------------------
    // Messages and dialogs
    // ---------------------------------------------------------------------

    private static ManagerWindow? s_shown;

    /// <summary>An error no page caught: a line in the message bar saying it was written down, instead of closing the app.</summary>
    internal static void ShowError(Exception ex) {
        try {
            s_shown?.Say($"Something went wrong ({ex.Message}). Ahziael kept running and wrote it down in Server > Logs.", isError: true, log: false);
        }
        catch (Exception) {
            // The message bar itself failed; the error is in the log anyway.
        }
    }

    /// <summary>
    /// A line in the message bar at the bottom. A red one (Ahziael refused or something failed) is also written to
    /// Server > Logs > "Ahziael's crashes and refusals", unless it was written there already.
    /// </summary>
    private string Say(string text, bool isError = false, bool log = true) {
        if (isError && log) {
            AppLogs.Refused(text);
        }

        _message.Text = text;
        _messageBar.Background = isError ? BAD : CARD;
        _message.Foreground = isError ? Brushes.White : null;
        _messageBar.IsVisible = true;

        return text;
    }

    /// <summary>
    /// Runs an action, showing any problem in the message bar instead of failing.
    /// </summary>
    private async Task Guard(Func<Task> action) {
        try {
            await action();
        }
        catch (Exception ex) when (ex is PanelException or AccountException or Imlight.RemoteAdmin.AccountTransferException) {
            Say(ex.Message, isError: true);
        }
        catch (Exception ex) {
            // Not a "no" Ahziael meant to say: written down with where in the code it happened.
            AppLogs.Error($"Something went wrong: {ex.Message}", ex);
            Say($"Something went wrong: {ex.Message}", isError: true, log: false);
        }
    }

    private Task Open(string path) {
        ServerManager.Open(path);

        return Task.CompletedTask;
    }

    private Task<bool> ConfirmAsync(string question) {
        var dialog = Dialog(question, null, out var ok);

        return dialog.ShowDialog<bool>(this);
    }

    private async Task<string?> AskAsync(string question, bool secret, string? initial = null) {
        var box = new TextBox { PasswordChar = secret ? '•' : '\0', Text = initial };
        var dialog = Dialog(question, box, out _);
        var confirmed = await dialog.ShowDialog<bool>(this);

        return confirmed ? box.Text : null;
    }

    private static Window Dialog(string question, Control? input, out Button ok) {
        var dialog = new Window {
            Title = Edition.NAME, Width = 420, SizeToContent = SizeToContent.Height, CanResize = false, Background = BACKGROUND,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        ManagerTheme.Apply(dialog);
        ok = Primary("OK");
        ok.Click += (_, _) => dialog.Close(true);
        var cancel = Plain("Cancel");
        cancel.Click += (_, _) => dialog.Close(false);
        var body = new StackPanel {
            Margin = new Thickness(22), Spacing = 16,
            Children = {
                new DockPanel {
                    Children = {
                        WithDock(WithMargin(new Border { VerticalAlignment = VerticalAlignment.Top, Child = ManagerTheme.Tile("info", ManagerTheme.Accent("accent"), 32) }, new Thickness(0, 0, 14, 0)), Dock.Left),
                        WithCenter(new TextBlock { Text = question, TextWrapping = TextWrapping.Wrap, FontSize = ManagerTheme.FONT_HEADING }),
                    },
                },
            },
        };
        if (input is not null) {
            body.Children.Add(input);
        }

        body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, ok } });
        dialog.Content = body;

        return dialog;
    }

    // ---------------------------------------------------------------------
    // Building blocks
    // ---------------------------------------------------------------------

    private Button Action(Button button, Func<Task> action) {
        button.Click += async (_, _) => {
            button.IsEnabled = false;
            try {
                await Guard(action);
            }
            finally {
                button.IsEnabled = true;
            }
        };

        return button;
    }

    // Each tab's icon and the one line its header says it is for.
    private static readonly Dictionary<string, (string Icon, string Line)> s_tabs = new() {
        ["Play"] = ("play", "Play Wizard101 on your server, on a friend's, or with friends."),
        ["Commands"] = ("terminal", "Every chat command the server knows, ready to copy."),
        [OVERLAY] = ("sparkle", "What Ahziael draws over the Wizard101 window: design it with fonts, colours and gradients, no code. The server can require it."),
        ["Wiki"] = ("book", "Look up any creature, spell or item like a wiki: a creature's school, rank, health, places, spells, cheats and drops; who casts or teaches a spell; who drops or sells an item."),
        ["Locations"] = ("map", "Every zone and place of the game by the name players know (Unicorn Way) and its code name (WC_Unicorn): teleport there, lock or unlock it, and who can teleport into its rooms, all in one place. .tp takes either name."),
        ["Lookup"] = ("search", "Find any command, item, spell, creature, zone or quest and its ID."),
        ["My Quests"] = ("flag", "Your quest book and the story as a path: the step you are on, what comes next, and buttons to go there, complete a step or finish a quest. Updates by itself while you play."),
        ["Quests"] = ("flag", "Which quests your wizard has done and which come next, with Start and Teleport buttons."),
        ["Phrases"] = ("quote", "Every line of the game's text, by number, for .ca and boss cheat lines."),
        ["Spells"] = ("cards", "Every spell card, as the game draws it."),
        ["Gear"] = ("shield", "Every hat, robe, wand, mount, pet and bundle, as the game's item tooltip shows it."),
        ["Furniture"] = ("home", "Every house item: furniture, decorations, wall hangings, plants, music scrolls and castle blocks, ready to give to your wizard."),
        ["Items"] = ("bag", "Every other item: reagents, jewels, pins, pet snacks, elixirs, henchmen, emotes, transformations and packs, ready to give to your wizard."),
        ["Badges"] = ("crown", "Every badge: what it is for, its reward, and buttons that give it or add to its count."),
        ["Recipes"] = ("flask", "Every crafting recipe: what it needs, what it makes, and recipe vendors of your own."),
        ["Vendors"] = ("bag", "Every vendor and trainer of the game: where they stand, what they sell and what they teach."),
        ["Pet Talents"] = ("star", "Every pet talent: May Casts, Will Casts, cards and stats, which pets have them, and buttons for your pet."),
        ["Pet Derby"] = ("bolt", "Every pet derby racing talent, which pets have them, and buttons for your pet."),
        ["Quest Tree"] = ("flag", "Every world's main story in order, with the side quests each quest opens and which ones this server has."),
        ["Spell Quests"] = ("star", "Every quest chain that ends in a spell, in order, with what each NPC says and where your wizard is."),
        ["Fast Forward"] = ("bolt", "Bring a wizard up to a level or a world: the server finishes the quests before it, in story order, with their real rewards and XP."),
        ["Unlearn Spells"] = ("undo", "Pick any spell your wizard knows and unlearn it: it leaves the spellbook and decks, and the training points it cost come back."),
        ["Collect Spells"] = ("sparkle", "Give a wizard every spell their finished quests, skipped side quests and trainers should have given them by now."),
        ["Monstrology"] = ("sparkle", "Give your wizard the game's own Summon Monster and Expel Monster treasure cards, for any monster with a Monstrology page."),
        ["Best Gear"] = ("shield", "The best gear for your level and school by the stat you want, slot by slot, and where to get each piece."),
        ["Bosses"] = ("crown", "Change a boss's health, stats, spells and cheats."),
        ["Player Cheats"] = ("bolt", "Your own cheats in battle, made from the same blocks as a boss's."),
        ["Customs"] = ("puzzle", "Your own creatures and areas, built from the game's."),
        ["Share"] = ("link", "Export any of your customs to one file to share, or import a friend's file safely."),
        ["Quest Editor"] = ("flag", "Change any quest's rewards, steps, giver, level and what it needs, or make quests of your own."),
        ["Guides"] = ("info", "Make a custom, and step-by-step help for everything else."),
        [WHATS_NEW] = ("sparkle", "What changed in each version of Ahziael: every version's patch notes, with a search."),
        [CREDITS] = ("heart", "Who made Imlight, Aurorium and Ahziael, and who helped find and hunt the bugs: thanks, credits, about."),
        [OVERVIEW] = ("eye", "Who is online right now, on which wizard, where and doing what, and when each account was last on: overview, online, players, who's on."),
        ["Server"] = ("server", "Start, restart and stop the server, and pick where the server comes from."),
        ["Game Modes"] = ("dice", "Whole-server modes such as Randomizer and Die = Delete, and what spell trainers ask for."),
        ["Battles and World"] = ("sword", "Switches for battles, pips, pets, jewels, houses and the world, Tamed Drops, and how fast plants grow."),
        [ZOOM_TAB] = ("user", "Zoom, the Story quest scout: his own page like every contender's, with his Overview, Issues and Logs."),
        [ZOOM_MIND_TAB] = ("flag", "Zoom's mind: the broken quests and broken quest steps Zoom found ahead of Ultimus and the teams, and the quests he scouted."),
        [TRUE_FORM_TAB] = ("user", "True Form, the helper bot anyone can call: where he is, who he helps, how he plays, his gear, jewels and look."),
        [STREET_BOTS_TAB] = ("users", "Bot Players: wizards the server plays in the streets so the game feels busy. Turn them on, how many, and the ones out now."),
        ["On and Off"] = ("power", "Turn any NPC, creature, zone or world of the game, or any of your customs, on or off, with no restart."),
        ["What NPCs Give"] = ("bag", "Pick an NPC and switch each quest it offers, and each item, treasure card or spell it sells or teaches, on or off."),
        ["Teleport Rooms"] = ("sigil", "Pick which rooms of dungeons, towers and instances can be teleported into: like the game, open to friends, or closed."),
        ["Animations"] = ("clock", "Every spell's animation time in detail: how long a round waits for it, how that adds up, and your own times, with no restart."),
        ["Events"] = ("clock", "Run the game's own events, such as the Deckathalon, Side Activity and Monthly Gauntlets, one after another from a queue."),
        ["Shops and Codes"] = ("bag", "Codes to redeem, member benefits, the Crown Shop, the Loyalty Store, the Bazaar bot and the Pet Hatching Kiosk bot."),
        ["Announcements"] = ("chat", "Change the words of everything the server announces or tells a player, turn any of it off, and send your own."),
        ["Logs"] = ("log", "Ahziael's crashes and refusals, and what the server and the game are writing down, as it happens."),
        ["Settings"] = ("gear", "Every setting of the server, with what each one does."),
        ["Accounts"] = ("users", "Who can log in to your server, and what they may do."),
        ["Game Files"] = ("folder", "Read the game's data files without ever changing them, and download them with Aurorium."),
        [Edition.NAME] = ("wrench", "Ahziael itself: updates, how it looks, privacy, its folders, and removing it."),
        ["Remote"] = ("link", "Manage an Imlight server on another PC with your Administrator account there, or let admins manage this one."),
        ["Account Transfer"] = ("download", "Download your account from a server you play on, and bring accounts from other servers into this one."),
        [QUEST_TEAM_TAB] = ("users", "Four wizards the server plays through the story by itself, like players: turn them on, see what they are doing, and when to tell you about an issue."),
        [QUEST_TEAM_WIZARDS_TAB] = ("users", "Pick a Quest Team wizard to see its stats, gear, deck and the quest it is on."),
        [QUEST_TEAM_ISSUES_TAB] = ("flag", "Every quest the Quest Team could not finish, when it got stuck, and quests that took too long, with what happened."),
        [QUEST_TEAM_LOGS_TAB] = ("log", "The Quest Team's quest log (each quest, its steps and how long it took) and what each wizard did."),
        [ULTIMUS_TAB] = ("user", "Ultimus, the Solo Quester: one Balance wizard the server plays through the Main Story alone. Its quest, stats, gear and deck."),
        [ULTIMUS_ISSUES_TAB] = ("flag", "Every quest Ultimus could not finish, with a debug report to fix it from."),
#if HELLHOUND
        [WATCH_TAB] = ("eye", "One bot at a time, live: its map as it moves, its quest, and its hand in battle."),
        [HELLHOUND_TAB] = ("download", "Hellhound's own version and its updates from the private bots repo."),
#endif
        [BOT_UPDATES_TAB] = ("download", "Which bots the server runs, every bot update with its notes, and live bot updates (the bots update without a new Ahziael)."),
        [ULTIMUS_AI_TAB] = ("user", "Optional AI chat for Ultimus on your own PC (Ollama or LM Studio): setup steps, model picks, PC scan and a test."),
        [ULTIMUS_LOGS_TAB] = ("log", "Ultimus's quest log and what it did, with odd things it noticed in pink."),
        [HIVE_MIND_TAB] = ("hive", "How the bots get each quest done: pages from the Hive mind folder on GitHub, and what this server's bots did, collected when the server starts."),
        [TCO7_TAB] = ("users", "The Calling of 7: seven wizards, one of each school, each its own Ultimus. Turn them on, let them talk and team up, and see each one."),
        ["Tulkar"] = ("user", "Tulkar, the TCO7's Ice wizard: the same page as Ultimus's, for Tulkar."),
        ["Cyndr"] = ("user", "Cyndr, the TCO7's Fire wizard: the same page as Ultimus's, for Cyndr."),
        ["Kurrent"] = ("user", "Kurrent, the TCO7's Storm wizard: the same page as Ultimus's, for Kurrent."),
        ["Mythis"] = ("user", "Mythis, the TCO7's Myth wizard: the same page as Ultimus's, for Mythis."),
        ["Idunn"] = ("user", "Idunn, the TCO7's Life wizard: the same page as Ultimus's, for Idunn."),
        ["Garm"] = ("user", "Garm, the TCO7's Death wizard: the same page as Ultimus's, for Garm."),
        ["Ra"] = ("user", "Ra, the TCO7's Balance wizard: the same page as Ultimus's, for Ra."),
        [KITHARAS_TAB] = ("users", "The Kitharas Family: twenty wizards, each its own Ultimus like the TCO7. Turn them on, set how many play, let them talk and team up, and see each one."),
        ["Kitharas Moon"] = ("user", "Kitharas Moon, the Kitharas Family's Ice wizard: the same page as Ultimus's, for Kitharas Moon."),
        ["Kitharas Hart"] = ("user", "Kitharas Hart, the Kitharas Family's Ice wizard: the same page as Ultimus's, for Kitharas Hart."),
        ["Kitharas Rock"] = ("user", "Kitharas Rock, the Kitharas Family's Storm wizard: the same page as Ultimus's, for Kitharas Rock."),
        ["Kitharas Andromeda"] = ("user", "Kitharas Andromeda, the Kitharas Family's Fire wizard: the same page as Ultimus's, for Kitharas Andromeda."),
        ["Kitharas Hydra"] = ("user", "Kitharas Hydra, the Kitharas Family's Ice wizard: the same page as Ultimus's, for Kitharas Hydra."),
        ["Kitharas Jackle"] = ("user", "Kitharas Jackle, the Kitharas Family's Balance wizard: the same page as Ultimus's, for Kitharas Jackle."),
        ["Kitharas Lamia"] = ("user", "Kitharas Lamia, the Kitharas Family's Fire wizard: the same page as Ultimus's, for Kitharas Lamia."),
        ["Kitharas Libra"] = ("user", "Kitharas Libra, the Kitharas Family's Myth wizard: the same page as Ultimus's, for Kitharas Libra."),
        ["Kitharas Shade"] = ("user", "Kitharas Shade, the Kitharas Family's Storm wizard: the same page as Ultimus's, for Kitharas Shade."),
        ["Kitharas Wraith"] = ("user", "Kitharas Wraith, the Kitharas Family's Fire wizard: the same page as Ultimus's, for Kitharas Wraith."),
        ["Lumeria of Kitharas"] = ("user", "Lumeria of Kitharas, the Kitharas Family's Myth wizard: the same page as Ultimus's, for Lumeria of Kitharas."),
        ["Kitharas Consumer"] = ("user", "Kitharas Consumer, the Kitharas Family's Balance wizard: the same page as Ultimus's, for Kitharas Consumer."),
        ["Kitharas Mordiael"] = ("user", "Kitharas Mordiael, the Kitharas Family's Storm wizard: the same page as Ultimus's, for Kitharas Mordiael."),
        ["Kitharas Devourer"] = ("user", "Kitharas Devourer, the Kitharas Family's Storm wizard: the same page as Ultimus's, for Kitharas Devourer."),
        ["Kitharas Hexation"] = ("user", "Kitharas Hexation, the Kitharas Family's Myth wizard: the same page as Ultimus's, for Kitharas Hexation."),
        ["Kitharas Sentence"] = ("user", "Kitharas Sentence, the Kitharas Family's Balance wizard: the same page as Ultimus's, for Kitharas Sentence."),
        ["Kitharas Was Silenced"] = ("user", "Kitharas Was Silenced, the Kitharas Family's Storm wizard: the same page as Ultimus's, for Kitharas Was Silenced."),
        ["Crimes Against Kitharas"] = ("user", "Crimes Against Kitharas, the Kitharas Family's Myth wizard: the same page as Ultimus's, for Crimes Against Kitharas."),
        ["Kitharas Umbella"] = ("user", "Kitharas Umbella, the Kitharas Family's Life wizard: the same page as Ultimus's, for Kitharas Umbella."),
        ["AlchemiZist of Kitharas"] = ("user", "AlchemiZist of Kitharas, the Kitharas Family's Fire wizard: the same page as Ultimus's, for AlchemiZist of Kitharas."),
    };

    /// <summary>What a tab that could not be built shows instead: the reason, and where it was written down.</summary>
    private static Control BrokenTab(string header, Exception ex) => new Border {
        Margin = new Thickness(26, 16), Padding = new Thickness(16), CornerRadius = new CornerRadius(ManagerTheme.RADIUS_SMALL),
        Background = ManagerTheme.SURFACE_HIGH_BRUSH, BorderBrush = BAD, BorderThickness = new Thickness(1),
        Child = new StackPanel {
            Spacing = 6,
            Children = {
                new TextBlock { Text = $"The {header} tab could not open.", FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                Sub($"Reason: {ex.Message}"),
                Sub("Every other tab works. This was written down in Server > Logs, under Ahziael's crashes and refusals."),
            },
        },
    };

    /// <summary>
    /// A tab inside one of the menu's pages: its icon and name along the top, and its one line on what it is for, small,
    /// over the tab.
    /// </summary>
    private static TabItem Tab(string header, Func<Control> build) {
        Control content;
        try {
            content = UiTiming.Measure($"build {header} tab", build);
        }
        catch (Exception ex) {
            // One broken tab shows what went wrong in its own place; the rest of Ahziael opens as usual.
            AppLogs.Error($"The {header} tab could not be built (Ahziael opened without it)", ex, kind: AppLogs.CRASH);
            content = BrokenTab(header, ex);
        }

        // A tab missing from the list above gets a plain icon instead of stopping the whole app (v0.10.793-794 would not
        // open at all because the Monstrology tab had no line here).
        var (icon, line) = s_tabs.TryGetValue(header, out var look) ? look : ("sliders", "");
        var about = new TextBlock {
            Text = line, FontSize = ManagerTheme.FONT_SMALL, Foreground = MUTED, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(26, 2, 26, 0), MaxWidth = ManagerTheme.TWO_COLUMN_MAX_WIDTH - 4,
        };
        var top = new StackPanel { Children = { about } };
        if (s_testingTools.Contains(header)) {
            top.Children.Add(TestingToolNote());
        }

        var tab = new TabItem {
            Tag = header,
            Classes = { "sub" },
            Header = ManagerTheme.SubTabHeader(icon, ManagerTheme.Accent(header), header),
            Content = new DockPanel { Children = { WithDock(top, Dock.Top), content } },
        };
        ToolTip.SetTip(tab, line);

        return tab;
    }

    // Tabs made for testing Imlight itself while it is built. They say so at the top. Those are out of the app.
    private static readonly HashSet<string> s_testingTools = [QUEST_TEAM_ISSUES_TAB, ULTIMUS_ISSUES_TAB];

    private static Control TestingToolNote() => new Border {
        Margin = new Thickness(24, 6, 24, 0), MaxWidth = ManagerTheme.TWO_COLUMN_MAX_WIDTH - 2, Padding = new Thickness(10, 6),
        CornerRadius = new CornerRadius(ManagerTheme.RADIUS_SMALL), Background = ManagerTheme.Brush(ManagerTheme.BLOCK_WHEN, 28),
        BorderBrush = ManagerTheme.Brush(ManagerTheme.BLOCK_WHEN, 120), BorderThickness = new Thickness(1),
        Child = new TextBlock {
            Text = "Testing tool: made by Niduus for testing Imlight while it is built. You don't need it to play or to run your server, " +
                "and what it shows is about Imlight's own testing, not your game.",
            TextWrapping = TextWrapping.Wrap, FontSize = ManagerTheme.FONT_SMALL,
        },
    };

    // On a wide window the cards go in two columns (CardColumns), from the left.
    private static Control Page(params Control[] cards) {
        var stack = new CardColumns {
            Margin = new Thickness(24, 12, 24, 24), MaxWidth = ManagerTheme.TWO_COLUMN_MAX_WIDTH,
        };
        stack.Children.AddRange(cards);

        return new ScrollViewer { Content = stack };
    }

    // A page that may grow wider than the others, for editors that use the room (the Player Cheats tab).
    private static Control WidePage(params Control[] cards) {
        var stack = new StackPanel { Margin = new Thickness(24, 12, 24, 24), Spacing = ManagerTheme.GAP, MaxWidth = ManagerTheme.WIDE_PAGE_MAX_WIDTH };
        stack.Children.AddRange(cards);

        return new ScrollViewer { Content = stack };
    }

    private static Border Card(Control content) => new() {
        Background = ManagerTheme.SURFACE_BRUSH, BorderBrush = LINE, BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(ManagerTheme.RADIUS), Padding = new Thickness(ManagerTheme.PAD), Child = content,
    };

    /// <summary>
    /// A section of a tab, as the block editor's are: a card with an icon tile in the tab's colour (or another named
    /// colour), a title and what it is for, that folds shut when its header is clicked.
    /// </summary>
    private static Section Fold(string icon, string accent, string title, string help, params Control[] body) {
        var stack = new StackPanel { Spacing = 10 };
        stack.Children.AddRange(body);
        return new Section(icon, ManagerTheme.Accent(accent), title, help, stack);
    }

    /// <summary>A section that starts folded shut, for what is used now and then (its title still shows).</summary>
    private static Section Shut(Section section) {
        section.SetOpen(false);

        return section;
    }

    /// <summary>A row with a "?" at its end that shows the longer words, so they are not in the way.</summary>
    private static Control WithHint(Control row, string hint) => new DockPanel {
        Children = { WithDock(WithMargin(HintBubble(hint), new Thickness(10, 0, 0, 0)), Dock.Right), row },
    };

    /// <summary>A switch (or a number box) on a row of its own, with what it does on the left.</summary>
    private static Control SwitchRow(string name, Control input, string? help = null) {
        var text = new StackPanel {
            VerticalAlignment = VerticalAlignment.Center, Spacing = 2,
            Children = { new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap } },
        };
        if (help is not null) {
            text.Children.Add(Sub(help));
        }

        input.VerticalAlignment = VerticalAlignment.Center;
        if (input is ToggleSwitch toggle) {
            toggle.MinWidth = 0;
        }

        return new Border {
            Background = ManagerTheme.SURFACE_HIGH_BRUSH, CornerRadius = new CornerRadius(ManagerTheme.RADIUS_SMALL), Padding = new Thickness(14, 6, 10, 6),
            Child = new DockPanel { Children = { WithDock(WithMargin(input, new Thickness(16, 0, 0, 0)), Dock.Right), text } },
        };
    }

    /// <summary>A log's dark, rounded well.</summary>
    private static Control LogWell(Control log) => new Border {
        CornerRadius = new CornerRadius(ManagerTheme.RADIUS_SMALL), ClipToBounds = true, BorderBrush = LINE, BorderThickness = new Thickness(1), Child = log,
    };

    /// <summary>The icon of a section of Imlight.ini on the Settings tab, and the colour of its tile.</summary>
    private static (string Icon, string Accent) SettingLook(string section) => section switch {
        "Global Settings" => ("gear", "Settings"),
        "Logging" => ("log", "Logs"),
        "Locale" or "World" => ("globe", "Lookup"),
        "Combat" or "Battle" or "Archmastery" or "Roshambo" or REWRITTEN_AI => ("sword", "Bosses"),
        "QuestSafety" => ("shield", "Quests"),
        "PvP" => ("swords", "Bosses"),
        "Die Delete" => ("skull", "bad"),
        "Character" => ("user", "Accounts"),
        "Mounts" => ("user", "Play"),
        "Pets" or "PetTokens" or "Hatching" or PET_CASTING => ("paw", "Play"),
        "Jewels" or "April Fools" => ("sparkle", "Customs"),
        "Minigames" => ("dice", "Commands"),
        "Randomizer" => ("dice", "Customs"),
        "Seamstress" or "CrownShop" or "Bazaar" or "HatchKiosk" or "HallVendors" or "Bank" => ("bag", "Game Files"),
        "Trainers" or "TrainerHall" => ("school", "Lookup"),
        "Housing" => ("home", "Play"),
        "Instance" => ("layers", "Customs"),
        "ID Lookup" => ("search", "Lookup"),
        "Database" => ("server", "Server"),
        _ when section.Contains("Server", StringComparison.OrdinalIgnoreCase) => ("server", "Server"),
        _ => ("sliders", "Tools"),
    };

    private static TextBlock Heading(string text) => new() { Text = text, FontSize = ManagerTheme.FONT_HEADING + 1, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 4) };

    private static TextBlock Sub(string text) => new() { Text = text, Foreground = MUTED, TextWrapping = TextWrapping.Wrap };

    // Buttons come in three kinds, the same on every tab: primary (the accent colour), plain and danger (red).
    private static Button Primary(string text) => ManagerTheme.MakeButton(text, primary: true);

    private static Button Plain(string text) => ManagerTheme.MakeButton(text, primary: false);

    private static Button Danger(Button button) {
        button.Classes.Add("danger");

        return button;
    }

    private static StackPanel Row(params Control[] controls) {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        row.Children.AddRange(controls);

        return row;
    }

    private static T Spaced<T>(T control) where T : Control {
        control.Margin = new Thickness(0, 0, 10, 8);
        // A box the page keeps (such as the "How many" box on Items, Furniture and Badges) is put in a new row each time
        // something is clicked: take it out of the old row first, or Avalonia stops the whole app (and the server with it).
        Detach(control);

        return control;
    }

    private static T WithDock<T>(T control, Dock dock) where T : Control {
        DockPanel.SetDock(control, dock);

        return control;
    }

    private static T WithCenter<T>(T control) where T : Control {
        control.VerticalAlignment = VerticalAlignment.Center;

        return control;
    }

    private static T WithMargin<T>(T control, Thickness margin) where T : Control {
        control.Margin = margin;

        return control;
    }

}
