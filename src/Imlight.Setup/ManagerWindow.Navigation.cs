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
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Imlight.Setup;

/// <summary>
/// The menu along the top and the Home page. The menu under the header holds a few pages; each page holds the old tabs as a second row of tabs. Every tab keeps its name as its Tag, so
/// SelectTab("Spells") still finds it. Home greets, runs the server, and searches everything at once.
/// </summary>
internal sealed partial class ManagerWindow {

    /// <summary>The side bar's pages after Home: name, icon, the short line under it, what it is for, and its tabs.</summary>
    private static readonly (string Name, string Icon, string Line, string About, string[] Tabs)[] s_groups =
#if HELLHOUND
    [
        ("Watch", "eye", "One bot, live", "Watch one bot at a time as it plays: its map, its quest and its hand in battle.", [WATCH_TAB]),
        (BOTS, "users", "Ultimus, TCO7, Kitharas, Zoom, True Form, Quest Team",
            "Every bot the server plays: its stats, gear, jewels, pets, deck, treasure cards, spells, quests, issues and logs.",
            [.. BotParts.SelectMany(p => p.Tabs)]),
        ("Hive mind", "hive", "How the bots do it",
            "How the bots get each quest done: pages from the Hive mind folder, and what this server's bots did.", [HIVE_MIND_TAB]),
        (HELLHOUND_TAB, "download", "Version and updates", "Hellhound's own version, and its updates from the private bots repo.", [HELLHOUND_TAB]),
    ];
#else
    [
        ("Play", "play", "Play and chat commands",
            // The game overlay and its designer.
            "Play Wizard101, design the game overlay, and find every chat command.", ["Play", OVERLAY, "Commands"]),
        // Your quests, the story's quest tree and the quest editor sit on one page.
        ("Quests", "flag", "Quests, story, editor",
            "Follow your wizard's quests, see every world's main story in order, and change any quest or make your own.",
            // A main quest testing list, story order, start to finish.
            ["My Quests", "Quests", "Spell Quests", "Quest Tree", "Quest Editor"]),
        // Catch up to a level or a world with the quests' real rewards, and the best gear for your level with where to
        // get it.
        ("Progress", "bolt", "Fast forward, best gear, spells",
            "Bring a wizard up to a level or a world with the quests' real rewards, find the best gear for your level and where to get it, collect the spells you should have, unlearn the ones you don't want, and give yourself Monstrology cards.",
            ["Fast Forward", "Best Gear", "Collect Spells", "Unlearn Spells", "Monstrology"]),
        // What you look up for your wizard first (spells, gear, items), then the house, places and pets, then the rest.
        ("Database", "search", "IDs, spells, gear, bosses",
            "Everything in the game, ready to search: a wiki page for every creature, spell and item, IDs, spell cards, gear, reagents, jewels, snacks and every other item, house items, badges, recipes, vendors and trainers, pet talents, bosses, and every line of text.",
            ["Wiki", "Lookup", "Locations", "Spells", "Gear", "Items", "Furniture", "Badges", "Recipes", "Vendors", "Pet Talents", "Pet Derby", "Bosses", "Phrases"]),
        ("Create", "puzzle", "Customs, cheats, announcements",
            "Build your own creatures and areas and share them, make cheats for yourself, test the bosses' cheats, and word what the server announces.",
            // The bosses with cheats to test, beside the cheat editor. Every custom can be exported and imported for
            // sharing (Share, beside Customs).
            ["Customs", "Share", "Player Cheats", "Announcements"]),
        // The Server tab held a pile of cards that change how the game plays; they get a page of their own.
        ("Game Rules", "dice", "Modes, battles, events, shops",
            "Change how the game plays on your server: game modes and spell trainers, battle and world switches, what is turned on or off, how long spell animations wait, events, and the shops and codes.",
            // Any NPC, creature, zone or world, the game's own or a custom, can be turned off and on. Every spell's
            // animation time in detail, and times of your own. What each NPC gives (quests, shop items, treasure cards,
            // spells), each with a switch. Which rooms of dungeons, towers and instances can be teleported into.
            ["Game Modes", "Battles and World", "On and Off", "What NPCs Give", "Teleport Rooms", "Animations", "Events", "Shops and Codes"]),
        // Ultimus, the TCO7, the Quest Team and the street Bot Players on one page of the side bar, each a part of its own
        // there (s_groupParts). Before: (Quest Team, ManagerWindow.QuestTeam.cs; Ultimus, ManagerWindow.Ultimus.cs) and
        // 2026-11-16 (TCO7, ManagerWindow.Tco7.cs) had a page each.
        (BOTS, "users", "Ultimus, TCO7, street bots",
            "Every wizard the server plays by itself: Ultimus the Solo Quester, the seven of the TCO7, " +
            "and the Bot Players who fill the streets.",
            [.. BotParts.SelectMany(p => p.Tabs)]),
        // Hive mind"... Tells the user how the bots complete each task" (ManagerWindow.HiveMind.cs).
        ("Hive mind", "hive", "How the bots do it",
            "How the bots get each quest done: pages from the Hive mind folder on GitHub, and what this server's bots did, collected when the server starts.",
            [HIVE_MIND_TAB]),
        ("Server", "server", "Start, settings, accounts, logs",
            "Run the server and set it up: start and stop, every setting, who can log in, logs, game files, and Ahziael itself.",
            // Ahziael on a server hosted on another PC, for its admins. Players take their account from one
            // server to another (Account Transfer). An overview of who is online, on what character, at
            // what location.
            [OVERVIEW, "Server", "Settings", "Accounts", "Logs", "Game Files", Edition.NAME, "Remote", "Account Transfer"]),
        ("Help", "info", "Guides, what's new, credits",
            "Step-by-step guides for everything, what changed in each version, and who made it all.",
            ["Guides", WHATS_NEW, CREDITS]),
    ];
#endif

    private const string BOTS = "Bots";

    /// <summary>The parts of the Bots page in the side bar: a heading each that opens its tabs.</summary>
    private static (string Name, string Icon, string[] Tabs)[] BotParts => [
        ("Ultimus", "user", [ULTIMUS_TAB, ULTIMUS_ISSUES_TAB, ULTIMUS_LOGS_TAB, ULTIMUS_AI_TAB]),
        ("TCO7", "users", Tco7TabNames),
        // The Kitharas Family and the Quest Team are out of Ahziael.
#if HELLHOUND
        ("Kitharas Family", "users", KitharasTabNames),
        ("Quest Team", "users", [QUEST_TEAM_TAB, QUEST_TEAM_WIZARDS_TAB, QUEST_TEAM_ISSUES_TAB, QUEST_TEAM_LOGS_TAB]),
#endif
        ("True Form", "user", [TRUE_FORM_TAB]),
        // (ManagerWindow.Zoom.cs).
        ("Zoom", "user", ZoomTabNames),
        ("Street bots", "users", [STREET_BOTS_TAB]),
        // The bots update on their own, without a new Ahziael (ManagerWindow.BotUpdates.cs).
        ("Bot updates", "download", [BOT_UPDATES_TAB]),
    ];

    /// <summary>A page's parts in the side bar, for the pages that have them.</summary>
    private static (string Name, string Icon, string[] Tabs)[]? PartsOf(string group) => group == BOTS ? BotParts : null;

    private const string HOME = "Home";

    private TabControl? _nav;
    private readonly Dictionary<string, TabControl> _groupTabs = [];
    private string? _shownPage;

    // Home.
    private readonly TextBox _homeSearch = new() {
        Watermark = "Search everything: pages, settings, commands, items, spells, creatures, zones and quests",
    };
    private readonly StackPanel _homeResults = new() { Spacing = 6 };
    // every search with filters like the Gear tab's, and results when the box is empty.
    private const string HOME_PAGES = "Pages";
    private const string HOME_SETTINGS = "Settings";
    private static readonly string[] s_homeLookIn = [Lookup.EVERYTHING, HOME_PAGES, HOME_SETTINGS, .. Lookup.KINDS.Skip(1)];
    private readonly ComboBox _homeLookIn = FilterCombo(s_homeLookIn, 150);
    private readonly ComboBox _homeHowMany = FilterCombo(["6", "25", "100"], 90);
    private readonly DispatcherTimer _homeSearchDelay = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private int _homeSearchVersion;
    private readonly Button _homePlay = Primary("Play Wizard101");
    private readonly Button _homeStart = Primary("Start server");
    private readonly Button _homeStop = Plain("Stop server");
    private readonly TextBlock _homeStatus = new() { Foreground = MUTED, TextWrapping = TextWrapping.Wrap };

    /// <summary>The side bar: Home, then a page for each group with its tabs along the top.</summary>
    private TabControl Navigation(Dictionary<string, TabItem> tabs) {
        var items = new List<TabItem> {
#if HELLHOUND
            NavItem(HOME, "home", "Kill switch, every bot, pause, updates", HellhoundHome()),
#else
            NavItem(HOME, "home", "Start here, search it all", HomePage()),
#endif
        };
        if (AI_GUIDE_ON) {
            items.Add(NavItem(AI_GUIDE, "chat", "Ask about Ahziael, with your own key", AiGuidePage()));
        }

        foreach (var group in s_groups) {
            var inner = new TabControl {
                Classes = { "subnav" }, Padding = new Thickness(0), TabStripPlacement = Dock.Top,
                ItemsSource = group.Tabs.Select(name => tabs[name]).ToArray(),
            };
            inner.SelectionChanged += (_, e) => {
                // A list or drop-down inside a tab sends its own SelectionChanged up here; only a new tab counts.
                if (e.Source == inner) {
                    PageChanged();
                }
            };
            _groupTabs[group.Name] = inner;
            items.Add(NavItem(group.Name, group.Icon, group.Line, inner));
        }

        var nav = new TabControl { Classes = { "topnav" }, Padding = new Thickness(0), TabStripPlacement = Dock.Top, ItemsSource = items };
        nav.SelectionChanged += (_, e) => {
            if (e.Source == nav) {
                PageChanged();
            }
        };
        _nav = nav;

        return nav;
    }

    private static TabItem NavItem(string name, string icon, string line, Control content) {
        var item = new TabItem {
            Tag = name,
            Classes = { "nav" },
            Header = ManagerTheme.NavHeader(icon, ManagerTheme.Accent(name), name),
            Content = content,
        };
        ToolTip.SetTip(item, line);

        return item;
    }

    /// <summary>The tab showing now (its name), or Home.</summary>
    private string? ShownPage() {
        if (_nav?.SelectedItem is not TabItem top || top.Tag is not string name) {
            return null;
        }

        return _groupTabs.TryGetValue(name, out var inner) ? (inner.SelectedItem as TabItem)?.Tag as string : name;
    }

    /// <summary>Shows the tab of that name (its Tag), or Home: its page in the side bar, and the tab on that page.</summary>
    private void SelectTab(string name) {
        if (_nav is null) {
            return;
        }

        var groupName = name is HOME or AI_GUIDE ? name : s_groups.FirstOrDefault(g => g.Tabs.Contains(name)).Name;
        if (groupName is null) {
            return;
        }

        if (_groupTabs.TryGetValue(groupName, out var inner)
            && inner.Items.OfType<TabItem>().FirstOrDefault(t => (t.Tag as string) == name) is { } tab) {
            inner.SelectedItem = tab;
        }

        if (_nav.Items.OfType<TabItem>().FirstOrDefault(t => (t.Tag as string) == groupName) is { } page) {
            _nav.SelectedItem = page;
        }
    }

    // ---------------------------------------------------------------------
    // Jump to (in the header, on every page)
    // ---------------------------------------------------------------------

    // A box at the top of every page. (mockup "Search 2"): it opens the search window (ManagerWindow.SearchWindow.cs),
    // which finds everything.
    private readonly TextBox _jumpBox = new() { Watermark = "Search everything (Ctrl+K)", Width = 300, VerticalAlignment = VerticalAlignment.Center };

    private Control JumpBox() {
        _jumpBox.GotFocus += (_, _) => {
            var typed = _jumpBox.Text ?? "";
            _jumpBox.Text = "";
            OpenSearchWindow(typed);
        };
        _jumpBox.TextChanged += (_, _) => {
            if (!string.IsNullOrEmpty(_jumpBox.Text)) {
                var typed = _jumpBox.Text;
                _jumpBox.Text = "";
                OpenSearchWindow(typed);
            }
        };
        ToolTip.SetTip(_jumpBox, "Ctrl+K. Finds pages, settings, commands, creatures, NPCs, quests, spells, items, places and patch notes.");

        return new Panel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0), Children = { _jumpBox } };
    }

    // ---------------------------------------------------------------------
    // Home
    // ---------------------------------------------------------------------

    private Control HomePage() {
        Action(_homePlay, async () => Say(await _manager.PlayHereAsync()));
        Action(_homeStart, () => Task.FromResult(Say(_manager.StartServer())));
        Action(_homeStop, async () => {
            if (await ConfirmAsync("Stop the server? Everyone playing is disconnected.")) {
                Say(await Task.Run(() => _manager.StopServer()));
            }
        });
        Danger(_homeStop);

        _homeSearchDelay.Tick += async (_, _) => {
            _homeSearchDelay.Stop();
            await Guard(RenderHomeSearchAsync);
        };
        _homeSearch.TextChanged += (_, _) => {
            _homeSearchDelay.Stop();
            _homeSearchDelay.Start();
        };
        _homeSearch.FontSize = 15;
        _homeSearch.MinHeight = 42;
        _homeResults.Children.Add(HomeSearchTip());
        WhenFiltersChange(() => _ = Guard(RenderHomeSearchAsync), _homeLookIn, _homeHowMany);
        // The empty search lists the pages (and with Look in, everything of that kind) from the start.
        Dispatcher.UIThread.Post(() => _ = Guard(RenderHomeSearchAsync), DispatcherPriority.Background);

        var hero = new Border {
            Background = ManagerTheme.Gradient(60), BorderBrush = ManagerTheme.Brush(ManagerTheme.ACCENT_LIGHT, 110), BorderThickness = new Thickness(1),
            Effect = ManagerTheme.Glow(ManagerTheme.ACCENT, 30, 0.45),
            CornerRadius = new CornerRadius(ManagerTheme.RADIUS), Padding = new Thickness(26, 22),
            Child = new DockPanel {
                Children = {
                    WithDock(new Border {
                        Margin = new Thickness(0, 0, 20, 0), VerticalAlignment = VerticalAlignment.Top,
                        Child = ManagerTheme.Tile("sparkle", ManagerTheme.Gradient(), 64),
                    }, Dock.Left),
                    new StackPanel {
                        Spacing = 8,
                        Children = {
                            new TextBlock { Text = $"Welcome to {Edition.NAME}", FontSize = 28, FontWeight = FontWeight.Bold },
                            new TextBlock {
                                Text = "Your own Wizard101 server, all in one place. Pick a page from the list on the left, or search for anything (Ctrl+K).",
                                Foreground = ManagerTheme.Brush(ManagerTheme.TEXT_SOFT), TextWrapping = TextWrapping.Wrap,
                            },
                            _homeStatus,
                            new WrapPanel {
                                Margin = new Thickness(0, 6, 0, 0),
                                Children = {
                                    Spaced(_homePlay), Spaced(_homeStart), Spaced(_homeStop),
                                },
                            },
                        },
                    },
                },
            },
        };

        var cards = new List<Control> {
            hero,
            HomeWhosOnline(),
            HomeLostItems(),
            HomeCreateOnLogin(),
            HomeWhatsNew(),
            Fold("search", HOME, "Search everything",
                "Every page, setting, command, item, spell, creature, zone and quest at once.",
                _homeSearch,
                SearchFilters(SearchFilter("Look in", _homeLookIn), SearchFilter("How many of each", _homeHowMany)),
                _homeResults),
        };
        foreach (var group in s_groups) {
            var tiles = new WrapPanel();
            foreach (var name in group.Tabs) {
                tiles.Children.Add(PageTile(name));
            }

            cards.Add(Fold(group.Icon, group.Name, group.Name, group.About, tiles));
        }

        return Page([.. cards]);
    }

    /// <summary>A tab as a button on Home: its icon, name and what it is for. It opens the tab.</summary>
    private Button PageTile(string name) {
        var (icon, line) = s_tabs[name];
        var tile = new Button {
            Classes = { "ui" }, Width = 288, Margin = new Thickness(0, 0, 10, 10), Padding = new Thickness(12, 10),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Content = new DockPanel {
                Children = {
                    WithDock(new Border { Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Top, Child = ManagerTheme.Tile(icon, ManagerTheme.Accent(name), 36) }, Dock.Left),
                    new StackPanel {
                        Spacing = 2,
                        Children = {
                            new TextBlock { Text = name, FontWeight = FontWeight.SemiBold },
                            new TextBlock { Text = line, FontSize = ManagerTheme.FONT_SMALL, FontWeight = FontWeight.Normal, Foreground = MUTED, TextWrapping = TextWrapping.Wrap },
                        },
                    },
                },
            },
        };
        tile.Click += (_, _) => SelectTab(name);

        return tile;
    }

    private static TextBlock HomeSearchTip() => Sub("Type a name, an ID or a few words, such as Fire Cat, Malistaire, unlimited mana or 1317127. " +
                                                    "The search box at the top of every page (Ctrl+K) finds everything too; Ctrl+F searches the tab you are on.");

    /// <summary>
    /// Home's results: matching tabs, settings and Lookup entries (a group for each kind), and a quick search of each tab
    /// that has one. Look in keeps it to one kind; an empty search lists them all.
    /// </summary>
    private async Task RenderHomeSearchAsync() {
        var version = ++_homeSearchVersion;
        var query = (_homeSearch.Text ?? "").Trim();
        var lookIn = _homeLookIn.SelectedItem as string ?? Lookup.EVERYTHING;
        var most = int.TryParse(_homeHowMany.SelectedItem as string, out var n) ? n : 6;
        bool Wanted(string kind) => lookIn == Lookup.EVERYTHING || lookIn == kind;

        // The ID lists load once, the first time anything is searched.
        if (query.Length > 0 || (lookIn != Lookup.EVERYTHING && lookIn != HOME_PAGES)) {
            await LoadLookupAsync();
        }

        if (version != _homeSearchVersion) {
            return;
        }

        var rows = new List<Control>();
        if (query.Length == 0) {
            rows.Add(HomeSearchTip());
        }

        // Tabs.
        if (Wanted(HOME_PAGES)) {
            var tabRows = new List<Control>();
            foreach (var group in s_groups) {
                foreach (var name in group.Tabs) {
                    var (icon, line) = s_tabs[name];
                    if (SearchText.Matches($"{name} {group.Name} {line}", query)) {
                        var tab = name;
                        tabRows.Add(ResultRow(icon, name, name, $"{group.Name} page. {line}", () => SelectTab(tab)));
                    }
                }
            }

            if (AI_GUIDE_ON && SearchText.Matches($"{AI_GUIDE} ai claude help ask question chat assistant", query)) {
                tabRows.Add(ResultRow("chat", AI_GUIDE, AI_GUIDE, "Ask anything about Ahziael and the server, with your own key.", () => SelectTab(AI_GUIDE)));
            }

            AddGroup(rows, HOME_PAGES, tabRows);
        }

        // Settings: with an empty search only when asked for by Look in, as there are hundreds.
        if (lookIn == HOME_SETTINGS || (lookIn == Lookup.EVERYTHING && query.Length > 0)) {
            try {
                if (_settings.Count == 0) {
                    LoadSettings();
                }
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or PanelException) {
                // No settings file yet (the server was never built); the other results still show.
            }

            var settings = _settings.SelectMany(g => g.Settings)
                .Where(s => SearchText.Matches($"{s.Section} {s.Key} {SearchText.SplitCamel(s.Key)} {s.Help}", query))
                .ToList();
            AddGroup(rows, settings.Count > most ? $"Settings ({settings.Count:N0}, showing {most})" : "Settings", [.. settings.Take(most).Select(s => ResultRow("gear", "Settings",
                $"{s.Section}: {SearchText.SplitCamel(s.Key)}", s.Help, () => {
                    SelectTab("Settings");
                    _settingSearch.Text = s.Key;
                }))]);
        }

        // Commands, items, spells, creatures, zones and quests (the Lookup tab's lists), a group for each kind.
        if (_lookup is not null && (query.Length > 0 || Lookup.KINDS.Contains(lookIn)) && lookIn is not (HOME_PAGES or HOME_SETTINGS)) {
            foreach (var kind in Lookup.KINDS.Skip(1).Where(Wanted)) {
                var found = _lookup.Search(kind, query, most, out var total);
                var kindRows = found.Select(entry => ResultRow(KindIcon(entry.Kind), "Lookup", entry.Name,
                    string.Join(" · ", new[] { entry.Kind, entry.Id.Length > 0 ? $"ID {entry.Id}" : "", entry.Typed ?? "", entry.Detail }.Where(t => t.Length > 0)),
                    () => {
                        // A creature, spell or item opens its Wiki page; the rest the Lookup tab.
                        if (entry.Kind is "Creature" or "Spell" or "Item" && entry.Id.Length > 0) {
                            OpenInWiki(entry.Kind, entry.Id);
                        }
                        else {
                            OpenInLookup(kind, query);
                        }
                    }, entry.Typed ?? (entry.Id.Length > 0 ? entry.Id : null))).ToList();
                if (total > most) {
                    kindRows.Add(ResultRow("search", "Lookup", $"See all {total:N0} in Lookup", "Opens the Lookup tab with this search.",
                        () => OpenInLookup(kind, query)));
                }

                AddGroup(rows, total > most ? $"{KindPlural(kind)} ({total:N0})" : KindPlural(kind), kindRows);
            }
        }

        // Each tab's own search, with this query typed in.
        if (query.Length > 0 && lookIn == Lookup.EVERYTHING) {
            AddGroup(rows, "Search a tab", [.. SearchableTabs().Select(t => ResultRow(s_tabs[t.Tab].Icon, t.Tab, $"Search {t.Tab} for \"{query}\"",
                $"Opens the {t.Tab} tab with this search.", () => {
                    SelectTab(t.Tab);
                    t.Box.Text = query;
                }))]);
        }

        if (query.Length > 0 && rows.Count == 0) {
            rows.Add(Sub("Nothing matches. Try fewer words, or set Look in back to Everything."));
        }

        _homeResults.Children.Clear();
        _homeResults.Children.AddRange(rows);
    }

    /// <summary>Opens the Lookup tab on one kind with this search typed in.</summary>
    private void OpenInLookup(string kind, string query) {
        SelectTab("Lookup");
        _lookupKind.SelectedItem = kind;
        _lookupSearch.Text = query;
    }

    private static string KindPlural(string kind) => kind switch {
        "NPC" => "NPCs",
        "Command" => "Commands",
        _ => kind + "s",
    };

    private static void AddGroup(List<Control> rows, string title, List<Control> found) {
        if (found.Count == 0) {
            return;
        }

        rows.Add(new TextBlock {
            Text = title.ToUpperInvariant(), FontSize = 11, FontWeight = FontWeight.Bold, Foreground = MUTED,
            Margin = new Thickness(2, rows.Count == 0 ? 2 : 10, 0, 0),
        });
        rows.AddRange(found);
    }

    /// <summary>The tabs with a search box of their own, for Home's "Search a tab" rows.</summary>
    private IEnumerable<(string Tab, TextBox Box)> SearchableTabs() => [
        (WIKI, _wikiSearch), ("Spells", _spellsSearch), ("Gear", _gearSearch), ("Furniture", _furnitureSearch), ("Items", _itemsSearch), ("Badges", _badgesSearch), ("Locations", _locationsSearch), ("Recipes", _recipeSearch), ("Vendors", _vendorSearch), ("Pet Talents", _petTalentPage.Search), ("Pet Derby", _petDerbyPage.Search), ("Quest Tree", _qtSearch), ("Spell Quests", _sqSearch), ("Phrases", _phraseSearch),
        ("Quests", _questSearch), ("Bosses", _bossSearch), ("Commands", _commandSearch), ("Announcements", _announcementSearch),
        ("Lookup", _lookupSearch), ("Settings", _settingSearch), ("Customs", _customListSearch), ("Share", _shareSearch), ("Accounts", _accountSearch),
        ("Logs", _logSearch), (WHATS_NEW, _notesSearch),
    ];

    private static string KindIcon(string kind) => kind switch {
        "Command" => "terminal",
        "Bundle" => "gift",
        "Item" => "bag",
        "Spell" => "cards",
        "Creature" => "skull",
        "NPC" => "user",
        Lookup.TELEPORT_AREA => "map",
        "Quest" => "flag",
        "Phrase" => "quote",
        _ => "search",
    };

    /// <summary>One result on Home: an icon in its tab's colour, a name and a line. Clicking it opens where it lives.</summary>
    private Control ResultRow(string icon, string accent, string title, string line, Action open, string? copy = null) {
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        if (copy is not null) {
            buttons.Children.Add(Action(Plain("Copy"), () => CopyAsync(copy)));
        }

        var item = ManagerTheme.Item(new DockPanel {
            Children = {
                WithDock(WithMargin(buttons, new Thickness(10, 0, 0, 0)), Dock.Right),
                WithDock(new Border { Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center, Child = ManagerTheme.Tile(icon, ManagerTheme.Accent(accent), 30) }, Dock.Left),
                new StackPanel {
                    VerticalAlignment = VerticalAlignment.Center, Spacing = 1,
                    Children = {
                        new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                        new TextBlock { Text = line, FontSize = ManagerTheme.FONT_SMALL, Foreground = MUTED, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 2, TextWrapping = TextWrapping.Wrap },
                    },
                },
            },
        });
        item.Cursor = new Cursor(StandardCursorType.Hand);
        item.PointerEntered += (_, _) => item.Background = ManagerTheme.Brush(ManagerTheme.SURFACE_HOVER);
        item.PointerExited += (_, _) => item.Background = ManagerTheme.SURFACE_HIGH_BRUSH;
        item.PointerReleased += (_, e) => {
            // A click on the row, not on its Copy button.
            if (e.InitialPressMouseButton == MouseButton.Left && e.Source is Visual source && !IsInside<Button>(source, item)) {
                open();
            }
        };

        return item;
    }

    private static bool IsInside<T>(Visual source, Visual stop) where T : Visual {
        for (Visual? at = source; at is not null && at != stop; at = at.GetVisualParent()) {
            if (at is T) {
                return true;
            }
        }

        return false;
    }

    /// <summary>Home's server line and buttons, after the header's badge.</summary>
    private void ShowHomeStatus(ServerStatus status) {
        _homeStatus.Text = status.Ready ? "● The server is running and ready for players."
            : status.Running ? "● The server is starting…"
            : "● The server is stopped. Play Wizard101 starts it for you.";
        _homeStatus.Foreground = status.Ready ? GOOD : status.Running ? WARN : MUTED;
        if (RemoteSession.Current is { } remote) {
            _homeStatus.Text = remote.Connected
                ? $"● You are managing {remote.Label}, on another PC. Play Wizard101 logs in there."
                : $"● Reconnecting to {remote.Label}…";
        }

        // Only the host's PC starts and stops its server (Server > Remote).
        _homeStart.IsEnabled = !status.Running && !IsRemote;
        _homeStop.IsEnabled = status.Running && !IsRemote;
        _homePlay.IsEnabled = status.ClientFound;
        RefreshWhosOnline(status.Running);
        RefreshLostItems();
    }

    // ---------------------------------------------------------------------
    // Search boxes
    // ---------------------------------------------------------------------

    private static bool s_searchBoxesHooked;

    // Before any box is made: the window's own search boxes are made with it.
    static ManagerWindow() => HookSearchBoxes();

    /// <summary>
    /// Gives every search box in the app (any box whose hint starts with "Search") a magnifying glass, a clear button
    /// and Esc to clear it. It hooks the hint itself, so boxes made later (inside the block editor) get them too.
    /// </summary>
    private static void HookSearchBoxes() {
        if (s_searchBoxesHooked) {
            return;
        }

        s_searchBoxesHooked = true;
        TextBox.WatermarkProperty.Changed.AddClassHandler<TextBox>((box, _) => DecorateSearchBox(box));
    }

    private static bool IsSearchBox(TextBox box) => box.Watermark?.StartsWith("Search", StringComparison.OrdinalIgnoreCase) == true;

    private static void DecorateSearchBox(TextBox box) {
        if (!IsSearchBox(box) || box.InnerLeftContent is not null) {
            return;
        }

        box.InnerLeftContent = new Border {
            Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
            Child = ManagerTheme.Icon("search", 15, MUTED),
        };
        var clear = new Button {
            Classes = { "clear" }, Content = ManagerTheme.Icon("close", 12, MUTED), Focusable = false,
            IsVisible = !string.IsNullOrEmpty(box.Text),
        };
        ToolTip.SetTip(clear, "Clear the search (Esc)");
        clear.Click += (_, _) => {
            box.Text = "";
            box.Focus();
        };
        box.InnerRightContent = clear;
        box.PropertyChanged += (_, e) => {
            if (e.Property == TextBox.TextProperty) {
                clear.IsVisible = !string.IsNullOrEmpty(box.Text);
            }
        };
        box.KeyDown += (_, e) => {
            if (e.Key == Key.Escape && !string.IsNullOrEmpty(box.Text)) {
                box.Text = "";
                e.Handled = true;
            }
        };
    }

    /// <summary>Ctrl+K: the Jump to box at the top. Ctrl+F: the search box of the tab showing.</summary>
    private void OnShortcutKey(object? sender, KeyEventArgs e) {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) {
            return;
        }

        if (e.Key == Key.K) {
            OpenSearchWindow();
            e.Handled = true;
        }
        else if (e.Key == Key.F) {
            if (ShownSearchBox() is { } box) {
                FocusLater(box);
                e.Handled = true;
            }
        }
    }

    private TextBox? ShownSearchBox() {
        if (_nav?.SelectedItem is not TabItem top || top.Tag is not string name) {
            return null;
        }

        if (name == HOME) {
            return _homeSearch;
        }

        var content = _groupTabs.TryGetValue(name, out var inner) ? (inner.SelectedItem as TabItem)?.Content as ILogical : null;

        return content?.GetLogicalDescendants().OfType<TextBox>().FirstOrDefault(t => IsSearchBox(t) && t.IsEffectivelyVisible);
    }

    private static void FocusLater(TextBox box) => Dispatcher.UIThread.Post(() => {
        box.Focus();
        box.SelectAll();
    }, DispatcherPriority.Background);

}
