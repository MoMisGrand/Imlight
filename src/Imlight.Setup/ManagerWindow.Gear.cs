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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace Imlight.Setup;

/// <summary>
/// The Gear tab: every hat, robe, boots, wand, athame, amulet, ring, deck, mount and pet, searchable and filtered by
/// slot, school, level and Crowns. Clicking one shows the game's item tooltip as the game draws it: the name in cyan,
/// each stat in yellow with the game's own stat icon, the item cards, sockets, the level needed in red and the marks at
/// the bottom, each explained when pointed at. Its cards are painted below, as on the Spells tab, with its ID and a
/// button that gives it to the wizard playing here.
/// </summary>
internal sealed partial class ManagerWindow {

    private DetailsPopup? _gearPopup;

    private const string ALL_GEAR = "All gear";
    private const string NO_SCHOOL = "No school needed";
    private const double GEAR_TIP_WIDTH = 290;
    private const int GEAR_TEXT_CACHE = 1500;

    // The tooltip's colours, as the game's item tooltip has them.
    private const uint TIP_CYAN = 0xFF44E4F2;
    private const uint TIP_YELLOW = 0xFFFFE834;
    private const uint TIP_RED = 0xFFFF3A2E;
    private const uint TIP_ORANGE = 0xFFFFA126;
    private const uint TIP_WHITE = 0xFFFFFFFF;

    private static readonly string[] s_gearSorts = ["Name", "Level (high first)", "Level (low first)", "Template ID", "Picked stat (high first)", "School"];

    // The game's names for a pet's ages, 1 to 7, when its text files don't say.
    private static readonly string[] s_petAges = ["Baby", "Teen", "Adult", "Ancient", "Epic", "Mega", "Ultra"];

    private readonly TextBox _gearSearch = new() { Watermark = "Search by name or ID, such as Whalebird or 1770010" };
    private readonly ComboBox _gearSlot = new() { ItemsSource = new[] { ALL_GEAR }.Concat(GearBook.SLOTS).ToList(), SelectedIndex = 0, MinWidth = 130 };
    private readonly ComboBox _gearSchool = new() { MinWidth = 150 };
    private readonly NumericUpDown _gearLevelMin = new() { Minimum = 0, Maximum = 999, Increment = 10, FormatString = "0", Width = 120, Watermark = "Any" };
    private readonly NumericUpDown _gearLevelMax = new() { Minimum = 0, Maximum = 999, Increment = 10, FormatString = "0", Width = 120, Watermark = "Any" };
    private readonly ComboBox _gearSort = new() { ItemsSource = s_gearSorts, SelectedIndex = 0, MinWidth = 160 };
    private readonly CheckBox _gearCrowns = new() { Content = "Crowns only" };
    private readonly CheckBox _gearUnnamed = new() { Content = "Unnamed and test items" };
    // ("Cover every single detail possible to search for"): more of an item's details to filter by.
    private readonly ComboBox _gearRarity = FilterCombo([ANY_FILTER], 120);
    private readonly ComboBox _gearMark = FilterCombo([ANY_FILTER], 160);
    private readonly ComboBox _gearCardSchool = FilterCombo([ANY_FILTER], 130);
    private readonly NumericUpDown _gearSocketsMin = FilterNumber(1);
    private readonly NumericUpDown _gearSocketsMax = FilterNumber(1);
    private readonly NumericUpDown _gearGoldMin = FilterNumber(100, 130);
    private readonly NumericUpDown _gearGoldMax = FilterNumber(100, 130);
    private readonly CheckBox _gearHasCards = new() { Content = "Gives item cards" };
    private readonly CheckBox _gearInSet = new() { Content = "Part of a gear set" };
    private readonly CheckBox _gearRental = new() { Content = "Rentals only" };
    private readonly ComboBox _gearAuction = AuctionFilter();
    private readonly CheckBox _gearGoldOnly = new() { Content = "Costs gold only" };
    private readonly CheckBox _gearSold = new() { Content = "Sold by a vendor" };
    private readonly CheckBox _gearFavoritesOnly = FavoritesOnlyTick();
    private readonly TextBlock _gearCount = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ListBox _gearList = new() { Background = Brushes.Transparent, Classes = { "compact" } };
    private readonly Border _gearTooltipHost = new() { HorizontalAlignment = HorizontalAlignment.Center };
    // Bundle contents and spell cards, each row centered under the tooltip.
    private readonly StackPanel _gearCards = new() { HorizontalAlignment = HorizontalAlignment.Center };
    private readonly StackPanel _gearDetails = new() { Spacing = 4 };
    private readonly DispatcherTimer _gearDelay = new() { Interval = TimeSpan.FromMilliseconds(220) };

    // Painted words and the game's small pictures, kept so a tooltip shows at once the next time.
    private readonly Dictionary<(string Text, uint Color, int Size), Bitmap?> _gearText = [];
    private readonly Dictionary<string, Bitmap?> _gearPictures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _gearMarkPictures = [];

    private GearBook? _gearBook;
    private string? _gearProblem;
    private Task? _gearLoading;
    private GearItem? _gearPicked;
    private bool _gearFiltersFilled;

    private Control GearTab() {
        _gearDelay.Tick += (_, _) => {
            _gearDelay.Stop();
            RenderGearTab();
        };
        _gearSearch.TextChanged += (_, _) => {
            _gearDelay.Stop();
            _gearDelay.Start();
        };
        foreach (var box in new[] { _gearSlot, _gearSchool, _gearSort }) {
            box.SelectionChanged += (_, e) => {
                if (e.Source == box) {
                    RenderGearTab();
                }
            };
        }

        foreach (var number in new[] { _gearLevelMin, _gearLevelMax }) {
            number.ValueChanged += (_, _) => {
                _gearDelay.Stop();
                _gearDelay.Start();
            };
        }

        _gearCrowns.IsCheckedChanged += (_, _) => RenderGearTab();
        _gearUnnamed.IsCheckedChanged += (_, _) => RenderGearTab();
        WhenFiltersChange(RenderGearTab, _gearRarity, _gearMark, _gearCardSchool, _gearSocketsMin, _gearSocketsMax, _gearGoldMin, _gearGoldMax,
            _gearHasCards, _gearInSet, _gearRental, _gearAuction, _gearGoldOnly, _gearSold, _gearFavoritesOnly);
        WhenFavoritesChange(FAV_GEAR, RenderGearTab);
        _gearList.ItemTemplate = new FuncDataTemplate<GearItem>((item, _) => item is null ? new Panel() : GearRow(item));
        _gearList.SelectionChanged += (_, e) => {
            if (e.Source == _gearList && _gearList.SelectedItem is GearItem item && item != _gearPicked) {
                ShowGear(item);
            }
        };

        Control Labelled(string label, Control box) => new StackPanel {
            Spacing = 2, Margin = new Thickness(0, 0, 10, 6),
            Children = { new TextBlock { Text = label, Foreground = MUTED, FontSize = 12 }, box },
        };

        var filters = SearchFilters(
                Labelled("Slot", _gearSlot),
                Labelled("School", _gearSchool),
                Labelled("Level from", _gearLevelMin),
                Labelled("Level to", _gearLevelMax),
                Labelled("Sort by", _gearSort),
                WithMargin(_gearCrowns, new Thickness(4, 18, 0, 6)),
                WithMargin(_gearUnnamed, new Thickness(14, 18, 0, 6)),
                Labelled("Rarity", _gearRarity),
                Labelled("Mark", _gearMark),
                Labelled("School of its item cards", _gearCardSchool),
                Labelled("Sockets from", _gearSocketsMin),
                Labelled("Sockets to", _gearSocketsMax),
                Labelled("Gold cost from", _gearGoldMin),
                Labelled("Gold cost to", _gearGoldMax),
                Labelled("Bazaar (Auction House)", _gearAuction),
                WithTip(SearchTick(_gearGoldOnly), "Only items with a gold price and nothing else: no Crowns, Arena tickets or PvP coins. Many dropped items have a gold price too, so tick \"Sold by a vendor\" as well to see only what shops sell for gold."),
                SearchTick(_gearSold),
                SearchTick(_gearHasCards),
                SearchTick(_gearInSet),
                SearchTick(_gearRental),
                SearchTick(_gearFavoritesOnly),
                GearStatFilters());
        // The item as the game draws it on the left of the pop-up, its cards and details on the right.
        var details = new ScrollViewer {
            Content = new DockPanel {
                Children = {
                    WithDock(new Border { Margin = new Thickness(0, 0, 22, 0), VerticalAlignment = VerticalAlignment.Top, Child = _gearTooltipHost }, Dock.Left),
                    new StackPanel { Width = 420, Spacing = 12, Children = { _gearCards, _gearDetails } },
                },
            },
        };
        _gearPopup = new DetailsPopup("Item details", details, () => { _gearList.SelectedItem = null; ShowGear(null); }, by => StepList(_gearList, by));
        var root = new Panel {
            Children = {
                new DockPanel {
                    Margin = new Thickness(18, 10, 18, 14),
                    Children = {
                        WithDock(Card(new StackPanel {
                            Spacing = 10,
                            Children = {
                                MissingNote("the give-gear commands (.hat, .robe, .pet and the rest) are " + ServerSource.DefaultName +
                                    "'s. [Give to my wizard] sends .mod additem instead.", () => !_manager.HasGearCommands),
                                WithHint(_gearSearch, "Search by name or template ID, or narrow the list with the filters. Click an item to see its " +
                                    "tooltip as the game draws it, with its stats, item cards, sockets, the level it needs and its marks. Point at a " +
                                    "mark or a stat icon to read what it means. Unnamed and test items are the game's own copies with no name, " +
                                    "which players never see. Click the star on a row to make it a favorite: favorites show first."),
                                WithCount(filters, _gearCount), GearGuide(),
                            },
                        }), Dock.Top),
                        WithMargin(_gearList, new Thickness(0, 12, 0, 0)),
                    },
                },
                _gearPopup,
            },
        };
        ShowGear(null);

        // The tab reads the game's gear the first time it is opened.
        root.AttachedToVisualTree += (_, _) => _ = Guard(LoadGearTabAsync);

        return root;
    }

    private Task LoadGearTabAsync() {
        if (_gearBook is not null || _gearProblem is not null) {
            _ = Guard(LoadGearSellersAsync);
            RenderGearTab();

            return Task.CompletedTask;
        }

        return _gearLoading ??= LoadAsync();

        async Task LoadAsync() {
            _gearCount.Text = "Reading the gear and its pictures from your game files…";
            try {
                // The spells come first: item cards and pet cards are painted from them.
                if (_spellBook is null) {
                    await LoadSpellsTabAsync();
                }

                if (_spellBook is not { } book) {
                    throw new PanelException(_spellBookProblem ?? "Wizard101's game files could not be found, so the gear can't be shown.");
                }

                var gear = await Task.Run(() => GearBook.Load(book));
                _gearBook ??= gear;
                WriteGamePictureNames(book);
            }
            catch (Exception ex) {
                _gearProblem ??= ex is PanelException ? ex.Message : $"The gear could not be read from the game files: {ex.Message}";
            }
            finally {
                _gearLoading = null;
            }

            RenderGearTab();
            await LoadGearSellersAsync();
        }
    }

    /// <summary>
    /// Writes the names of the game's pictures to game-picture-names.txt in the app's folder, so the right stat and
    /// pet icons can be matched to the game's own files later.
    /// </summary>
    private void WriteGamePictureNames(SpellBook book) {
        try {
            File.WriteAllLines(Path.Combine(_manager.InstallFolder, "game-picture-names.txt"),
                book.ImageNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception) {
            // Only a help for matching icons; the tab works without it.
        }
    }

    private void FillGearFilters(GearBook gear) {
        if (_gearFiltersFilled) {
            return;
        }

        _gearFiltersFilled = true;
        _gearSchool.ItemsSource = new[] { ALL_SCHOOLS }.Concat(SchoolChoices(gear.Items.Select(GearSchool))).Append(NO_SCHOOL).ToList();
        _gearSchool.SelectedIndex = 0;
        FillFilterCombo(_gearRarity, gear.Items.Select(i => i.Rarity).OrderBy(r => r, StringComparer.OrdinalIgnoreCase));
        FillFilterCombo(_gearMark, gear.Items.SelectMany(i => i.Flags).OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
        FillFilterCombo(_gearCardSchool, SchoolChoices(gear.Items.SelectMany(i => i.Spells).Select(c => gear.Spell(c.Code)?.School ?? "")));
        FillGearStatFilters(gear);
    }

    private void RenderGearTab() {
        if (_gearBook is not { } gear) {
            _gearCount.Text = _gearProblem ?? "Reading the gear and its pictures from your game files…";
            _gearList.ItemsSource = null;

            return;
        }

        FillGearFilters(gear);
        var query = (_gearSearch.Text ?? "").Trim();
        var words = SearchText.Words(query);
        var id = uint.TryParse(query, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : (uint?) null;
        var slot = _gearSlot.SelectedItem as string ?? ALL_GEAR;
        var school = _gearSchool.SelectedItem as string ?? ALL_SCHOOLS;
        var min = (int?) _gearLevelMin.Value;
        var max = (int?) _gearLevelMax.Value;
        var crowns = _gearCrowns.IsChecked == true;
        var unnamed = _gearUnnamed.IsChecked == true;
        var stats = GearStatFilter();
        var rarity = FilterPick(_gearRarity);
        var mark = FilterPick(_gearMark);
        var cardSchool = FilterPick(_gearCardSchool);
        var hasCards = _gearHasCards.IsChecked == true;
        var inSet = _gearInSet.IsChecked == true;
        var rental = _gearRental.IsChecked == true;
        var goldOnly = _gearGoldOnly.IsChecked == true;
        var sold = _gearSold.IsChecked == true;
        var sellers = _furnitureSellers;
        var favorites = Favorites(FAV_GEAR);
        var favoritesOnly = _gearFavoritesOnly.IsChecked == true;

        var found = gear.Items.Where(i =>
            (id is not null ? i.Id == id || words.All(i.Haystack.Contains) : words.All(i.Haystack.Contains))
            // An item with no name of its own is a test or unused copy; it shows when asked for by its ID.
            && (unnamed || i.Name != i.Code || i.Id == id)
            && (slot == ALL_GEAR || i.Slot == slot)
            && (school == ALL_SCHOOLS || (school == NO_SCHOOL ? i.SchoolNeeded.Length == 0 : GearSchool(i).Equals(school, StringComparison.OrdinalIgnoreCase)))
            && (min is null || i.Level >= min)
            && (max is null || i.Level <= max)
            && (!crowns || i.CrownsOnly)
            && (stats is null || stats(i))
            && (rarity is null || i.Rarity.Equals(rarity, StringComparison.OrdinalIgnoreCase))
            && (mark is null || i.Flags.Contains(mark, StringComparer.OrdinalIgnoreCase))
            && (cardSchool is null || i.Spells.Any(c => gear.Spell(c.Code)?.School.Equals(cardSchool, StringComparison.OrdinalIgnoreCase) == true))
            && InFilterRange(i.Sockets.Count, _gearSocketsMin, _gearSocketsMax)
            && InFilterRange(i.GoldCost, _gearGoldMin, _gearGoldMax)
            && (!hasCards || i.Spells.Count > 0)
            && (!inSet || i.SetId != 0)
            && (!rental || i.Rental.Length > 0)
            && AuctionMatches(_gearAuction, i.Flags)
            && (!goldOnly || CostsGoldOnly(i.GoldCost, i.CrownsCost, i.CrownsOnly, i.OtherCurrencyCost))
            && (!sold || sellers.ContainsKey(i.Id))
            && (!favoritesOnly || favorites.Contains(GearKey(i))));

        List<GearItem> shown = _gearSort.SelectedIndex switch {
            1 => [.. found.OrderByDescending(i => i.Level).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)],
            2 => [.. found.OrderBy(i => i.Level).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)],
            3 => [.. found.OrderBy(i => i.Id)],
            4 => [.. found.Select(i => (Item: i, Key: GearStatSortKey(i))).OrderByDescending(p => p.Key)
                .ThenBy(p => p.Item.Name, StringComparer.OrdinalIgnoreCase).Select(p => p.Item)],
            5 => [.. found.OrderBy(i => SchoolRank(GearSchool(i))).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.Id)],
            // The exact name (or ID) first, then names that start with what was typed.
            _ => [.. found.OrderBy(i => !(i.Name.Equals(query, StringComparison.OrdinalIgnoreCase) || i.Id == id))
                .ThenBy(i => query.Length > 0 && !i.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
                .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.Level).ThenBy(i => i.Id)],
        };

        shown = [.. FavoritesFirst(shown, FAV_GEAR, GearKey)];
        _gearList.ItemsSource = shown;
        _gearCount.Text = shown.Count == 0
            ? favoritesOnly ? "None of your favorites match. Star an item to make it a favorite, or clear \"Only my favorites\"."
            : "Nothing matches. Clear the search or pick \"All\" in the filters."
            : $"{shown.Count:N0} of {gear.Items.Count:N0} items. Click one to see it as the game shows it.";
        if (_gearPicked is not null && shown.Contains(_gearPicked)) {
            _gearList.SelectedItem = _gearPicked;
        }
        // Typing only narrows the list: nothing is picked (and no details pop open) until an item is clicked.
    }

    /// <summary>Which vendors sell what (the same list as the Items and Furniture tabs), for "Sold by a vendor".</summary>
    private async Task LoadGearSellersAsync() {
        await LoadFurnitureSellersAsync();
        RenderGearTab();
    }

    private static string GearKey(GearItem item) => item.Id.ToString(CultureInfo.InvariantCulture);

    /// <summary>The school a piece of gear belongs to: the school needed to wear it, or else its own school, or "".</summary>
    private static string GearSchool(GearItem item)
        => item.SchoolNeeded.Length > 0 ? item.SchoolNeeded : IsAnySchool(item.School) ? "" : item.School;

    /// <summary>One item in the list: its school, its name, and its slot, level and ID underneath.</summary>
    private Control GearRow(GearItem item) {
        // A bundle's tiers differ by the level of what is inside.
        var level = item.Level > 0 || item.BundleItems.Count == 0 || _gearBook is not { } gear ? item.Level
            : item.BundleItems.Select(gear.Item).Max(i => i?.Level ?? 0);
        var line = $"{item.Slot}" + (level > 0 ? $"  ·  Level {level}+" : "") + $"  ·  ID {item.Id}";
        if (GearStatSummary(item) is { Length: > 0 } picked) {
            line += $"  ·  {picked}";
        }
        var marks = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        if (item.CrownsOnly) {
            marks.Children.Add(GearMark("CrownsOnly", 18));
        }

        if (item.Retired) {
            marks.Children.Add(GearMark("Retired", 18));
        }

        // The school's icon, or for gear any school may wear, a picture of its slot.
        var school = item.SchoolNeeded.Length > 0 ? item.SchoolNeeded : item.School;
        var badge = school.Length > 0 && !school.Equals("All", StringComparison.OrdinalIgnoreCase)
            ? SchoolBadge(school, 22)
            : ManagerTheme.Icon(item.Slot switch {
                "Mount" => "wing",
                "Pet" => "paw",
                "Deck" => "cards",
                "Wand" or "Athame" => "sword",
                "Ring" => "ring",
                "Amulet" => "sigil",
                "Bundle" => "gift",
                _ => "shield",
            }, 22, ManagerTheme.Accent("Gear"));

        return new DockPanel {
            Margin = new Thickness(2, 3),
            Children = {
                WithDock(FavoriteStar(FAV_GEAR, GearKey(item)), Dock.Left),
                WithDock(WithMargin(badge, new Thickness(0, 0, 10, 0)), Dock.Left),
                WithDock(marks, Dock.Right),
                new StackPanel {
                    Children = {
                        new TextBlock { Text = item.Name, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                        new TextBlock { Text = line, FontSize = 12, Foreground = MUTED },
                    },
                },
            },
        };
    }

    // ---------------------------------------------------------------------
    // The item, as the game shows it
    // ---------------------------------------------------------------------

    private void ShowGear(GearItem? item) {
        _gearPopup?.ShowFor(_gearList, item);

        _gearPicked = item;
        _gearCards.Children.Clear();
        _gearDetails.Children.Clear();
        if (item is null || _gearBook is not { } gear || _spellBook is not { } book) {
            _gearTooltipHost.Child = null;
            _gearDetails.Children.Add(Sub(_gearProblem ?? "Click an item to see it here as the game shows it, with its template ID."));

            return;
        }

        _gearTooltipHost.Child = GearTooltip(gear, book, item);
        if (item.BundleItems.Count > 0) {
            ShowBundleContents(gear, book, item);
        }

        // The item's cards, painted big below the tooltip as the game shows them beside it.
        var cards = item.Spells.Select(s => s.Code).Concat(item.Pet?.Spells ?? []).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(gear.Spell).OfType<SpellCard>().ToList();
        _gearCards.Children.Add(CardRow(cards, 118));

        var id = item.Id.ToString(CultureInfo.InvariantCulture);
        _gearDetails.Children.Add(new DockPanel {
            Children = {
                WithDock(WithCenter(Action(Plain("Copy"), () => CopyAsync(id))), Dock.Right),
                WithCenter(new SelectableTextBlock { Text = $"Template ID {id}", FontFamily = MONO, Foreground = GOOD }),
            },
        });
        _gearDetails.Children.Add(new WrapPanel {
            Children = {
                Spaced(Action(Primary("Give to my wizard"), () => {
                    var command = GiveGearCommand(item);
                    _manager.SendCommand(command);
                    Say($"Sent {command} ({item.Name}). Look in your backpack in the game.");

                    return Task.CompletedTask;
                })),
                Spaced(Action(Plain("Copy command"), () => CopyAsync(GiveGearCommand(item)))),
            },
        });
        _gearDetails.Children.Add(WithMargin(new Border { Height = 1, Background = LINE }, new Thickness(0, 4, 0, 6)));

        void Fact(string label, string value) {
            if (value.Length > 0) {
                _gearDetails.Children.Add(new DockPanel {
                    Children = {
                        WithDock(new TextBlock { Text = label, Width = 110, Foreground = MUTED }, Dock.Left),
                        new SelectableTextBlock { Text = value, TextWrapping = TextWrapping.Wrap },
                    },
                });
            }
        }

        Fact("Slot", item.Slot);
        Fact("School needed", item.SchoolNeeded.Length > 0 ? item.SchoolNeeded : "Any school");
        Fact("Level needed", item.Level > 0 ? $"{item.Level} or higher" : "Any level");
        Fact("Rarity", item.Rarity);
        var rental = GearBook.RentalWords(item.Rental).ToLowerInvariant();
        Fact("Kept", item.Rental.Length == 0 ? "For good" : $"For {rental}{(rental.StartsWith("1 ", StringComparison.Ordinal) ? "" : "s")}, then it is gone");
        Fact("Shop price", string.Join("  ·  ", new[] {
            item.GoldCost > 0 ? $"{item.GoldCost:N0} gold" : "", item.CrownsCost > 0 ? $"{item.CrownsCost:N0} Crowns" : "",
        }.Where(p => p.Length > 0)));
        if (item.Pet is { } pet) {
            Fact("Talents", $"{pet.Talents} pet talents and {pet.DerbyTalents} derby talents it can learn");
            Fact("Hatches in", pet.HatchTime);
        }

        var marks = GearMarks.MARKS.Where(m => item.Flags.Contains(m.Flag)).Select(m => MarkName(book, m.TextKey, m.Name)).ToList();
        Fact("Marks", marks.Count > 0 ? string.Join(", ", marks) : "None: it can be sold, traded and auctioned");
        Fact("Game's name", item.Code);
        Fact("File", item.File);
        ShowGearSet(gear, item);
    }

    // A row of spell cards, centered, wrapping when they don't fit.
    private Control CardRow(IReadOnlyList<SpellCard> cards, double width) {
        var row = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var card in cards) {
            row.Children.Add(WithMargin(SpellThumb(card.Id, card.School, width), new Thickness(4)));
        }

        return row;
    }

    /// <summary>
    /// A bundle's items under its own tooltip, each as the game's tooltip with its cards, as the game's bundle pictures
    /// show them side by side. A bundle inside a bundle (a set's tiers) shows its items too.
    /// </summary>
    private void ShowBundleContents(GearBook gear, SpellBook book, GearItem bundle) {
        var seen = new HashSet<uint> { bundle.Id };
        var others = new List<string>();
        void Walk(GearItem holder, int depth) {
            foreach (var id in holder.BundleItems) {
                if (!seen.Add(id)) {
                    continue;
                }

                if (gear.Item(id) is not { } inside) {
                    others.Add($"Item {id}");
                    continue;
                }

                if (inside.BundleItems.Count > 0 && depth < 3) {
                    var heading = WithMargin(GearText(inside.Name, TIP_CYAN, 18), new Thickness(0, 6, 0, 0));
                    heading.HorizontalAlignment = HorizontalAlignment.Center;
                    _gearCards.Children.Add(heading);
                    Walk(inside, depth + 1);
                    continue;
                }

                var tooltip = GearTooltip(gear, book, inside);
                tooltip.Margin = new Thickness(4);
                tooltip.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
                ToolTip.SetTip(tooltip, $"{inside.Slot}  ·  ID {inside.Id}. Click to see it on its own.");
                tooltip.PointerPressed += (_, _) => ShowGear(inside);
                tooltip.HorizontalAlignment = HorizontalAlignment.Center;
                _gearCards.Children.Add(tooltip);
                _gearCards.Children.Add(CardRow(inside.Spells.Select(sp => sp.Code).Concat(inside.Pet?.Spells ?? []).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(gear.Spell).OfType<SpellCard>().ToList(), 96));
            }
        }

        Walk(bundle, 0);
        if (others.Count > 0) {
            _gearCards.Children.Add(WithMargin(Sub($"Also in it (not gear): {string.Join(", ", others)}"), new Thickness(4)));
        }
    }

    /// <summary>The command that gives the item: the server's own give-gear command, or .mod additem on another copy.</summary>
    private string GiveGearCommand(GearItem item) => _manager.HasGearCommands ? item.Command : $".mod additem {item.Id}";

    /// <summary>
    /// The item's tooltip as the game draws it, top to bottom: name, pet lines, stats, deck limits, sockets, spells,
    /// what it needs and its marks. The words use the game's own font (WizardFancy from Root.wad's Fonts folder).
    /// </summary>
    private Control GearTooltip(GearBook gear, SpellBook book, GearItem item) {
        var lines = new StackPanel { Spacing = 1, HorizontalAlignment = HorizontalAlignment.Center };
        void Add(Control line) {
            line.HorizontalAlignment = HorizontalAlignment.Center;
            lines.Children.Add(line);
        }

        // A rental's time is part of its name in the game ("Whalebird Explorer (7 Day)"); a name without it gets it.
        var name = item.Rental.Length > 0 && !item.Name.Contains('(') ? $"{item.Name} ({GearBook.RentalWords(item.Rental)})" : item.Name;
        Add(GearText(name, TIP_CYAN, 21));

        if (item.Pet is { } pet) {
            if (item.Sockets.Any(s => s.Shape == "Star")) {
                Add(GearText(GameWords(book, "SocketsGUI_SocketAtAncient", "Socket at Ancient"), TIP_YELLOW, 19));
            }

            foreach (var (stat, max) in pet.MaxStats) {
                Add(TipLine(GearText($"{max} MAX", TIP_YELLOW, 19), GearIcon(stat.ToLowerInvariant(), $"{stat}: the most this pet's {stat.ToLowerInvariant()} can reach")));
            }
        }

        foreach (var stat in item.Stats) {
            var parts = new List<Control>();
            if (stat.Value.Length > 0) {
                parts.Add(GearText(stat.Value, TIP_YELLOW, 19));
            }

            if (stat.School.Length > 0) {
                parts.Add(WithTip(SchoolBadge(stat.School, 18), stat.Words));
            }

            parts.AddRange(stat.Icons.Select(icon => GearIcon(icon, stat.Words)));
            if (stat.After.Length > 0) {
                parts.Add(GearText(stat.After, TIP_YELLOW, 19));
            }

            var line = TipLine([.. parts]);
            ToolTip.SetTip(line, stat.Words);
            Add(line);
        }

        if (item.BundleItems.Count > 0) {
            Add(GearText(item.BundleItems.Count == 1 ? "1 item inside" : $"{item.BundleItems.Count} items inside", TIP_YELLOW, 18));
        }

        if (item.Deck is { } deck) {
            Add(GearText($"{deck.MaxSpells} MAX SPELLS", TIP_YELLOW, 18));
            Add(GearText($"{deck.MaxCopies} MAX COPIES", TIP_YELLOW, 18));
            Add(GearText($"{deck.MaxSchoolCopies} MAX SCHOOL COPIES", TIP_YELLOW, 18));
            Add(GearText($"{deck.MaxTreasureCards} MAX TREASURE CARDS", TIP_YELLOW, 18));
        }

        var sockets = item.Sockets.Where(s => item.Pet is null || s.Shape != "Star").ToList();
        if (sockets.Count > 0) {
            Add(GearText(GameWords(book, "SocketsGUI_SocketDivider", "SOCKETS"), TIP_ORANGE, 19));
            foreach (var socket in sockets) {
                var parts = new List<Control>();
                if (socket.Locked) {
                    parts.Add(GearIcon("lock", "Locked: unlock it with a socket wrench or Crowns before a jewel goes in"));
                }

                parts.Add(SocketShape(socket.Shape));
                parts.Add(GearText(GameWords(book, "SocketsGUI_SocketType" + SocketTextKey(socket.Shape), $"({socket.Shape})"), TIP_WHITE, 18));
                var line = TipLine([.. parts]);
                ToolTip.SetTip(line, $"A {socket.Shape.ToLowerInvariant()} socket" + (socket.Locked ? " that starts locked" : ""));
                Add(line);
            }
        }

        if (item.Spells.Count > 0) {
            Add(GearText(GameWords(book, "ItemStatsInfo_SpellsText", "Spells"), TIP_YELLOW, 19));
            Add(SpellIcons(gear, book, item.Spells.SelectMany(s => Enumerable.Repeat(s.Code, Math.Min(s.Copies, 4)))));
        }

        if (item.Pet is { Spells.Count: > 0 } petWithSpells) {
            var age = PetAge(book, petWithSpells.SpellsAtLevel);
            Add(GearText(GameWords(book, "ItemStatsInfo_SpellGivenAtPetLevel", "Spells at #1:$PetLevel$").Replace("#1:$PetLevel$", age), TIP_YELLOW, 19));
            Add(SpellIcons(gear, book, petWithSpells.Spells));
        }

        if (item.SchoolNeeded.Length > 0) {
            Add(WithTip(TipLine(SchoolBadge(item.SchoolNeeded, 18), GearText($"{item.SchoolNeeded} only", TIP_RED, 19)),
                $"Only a {item.SchoolNeeded} wizard can wear it."));
        }

        if (item.Level > 0) {
            Add(WithTip(GearText($"Level {item.Level}+", TIP_RED, 20), $"Your wizard must be level {item.Level} or higher to wear it."));
        }

        var marks = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(0, 4, 0, 0) };
        foreach (var mark in GearMarks.MARKS.Where(m => item.Flags.Contains(m.Flag))) {
            marks.Children.Add(GearMark(mark.Flag, 24));
        }

        if (marks.Children.Count > 0) {
            Add(marks);
        }

        // The game's tooltip frame: a dark blue panel inside a gold edge and a deep red border. The game's own frame
        // pictures are drawn by its GUI files, which the app can't read, so this is drawn in the same colours.
        return new Border {
            Width = GEAR_TIP_WIDTH,
            CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(3), Padding = new Thickness(2),
            BorderBrush = new SolidColorBrush(Color.FromRgb(118, 22, 16)),
            Background = new SolidColorBrush(Color.FromRgb(214, 168, 66)),
            Child = new Border {
                CornerRadius = new CornerRadius(2), Padding = new Thickness(10, 8, 10, 12),
                Background = new LinearGradientBrush {
                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                    GradientStops = {
                        new GradientStop(Color.FromRgb(30, 50, 82), 0),
                        new GradientStop(Color.FromRgb(18, 30, 54), 1),
                    },
                },
                Child = lines,
            },
        };
    }

    /// <summary>Pieces of a tooltip line side by side, centred on the line as the game puts them.</summary>
    private static StackPanel TipLine(params Control[] parts) {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var part in parts) {
            part.VerticalAlignment = VerticalAlignment.Center;
            line.Children.Add(part);
        }

        return line;
    }

    private static T WithTip<T>(T control, string tip) where T : Control {
        ToolTip.SetTip(control, tip);

        return control;
    }

    /// <summary>The small picture of each card under SPELLS, in a cyan square; pointing at one shows the card big.</summary>
    private Control SpellIcons(GearBook gear, SpellBook book, IEnumerable<string> codes) {
        var row = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var code in codes) {
            var card = gear.Spell(code);
            Control picture = card is not null && GearPicture(card.ImageName) is { } art
                ? new Image { Source = art, Stretch = Stretch.UniformToFill }
                : SchoolBadge(card?.School ?? "", 22);
            var box = new Border {
                Width = 34, Height = 34, Margin = new Thickness(2), ClipToBounds = true,
                BorderBrush = new SolidColorBrush(Color.FromUInt32(TIP_CYAN)), BorderThickness = new Thickness(2),
                Background = new SolidColorBrush(Color.FromRgb(20, 26, 40)),
                Child = picture,
            };
            if (card is not null) {
                box.PointerEntered += (_, _) => {
                    if (ToolTip.GetTip(box) is null) {
                        ToolTip.SetTip(box, SpellThumb(card.Id, card.School, 200));
                    }
                };
            }
            else {
                ToolTip.SetTip(box, $"{code} (not in the game's spell list)");
            }

            row.Children.Add(box);
        }

        return row;
    }

    private static string PetAge(SpellBook book, int level) {
        var index = Math.Clamp(level, 1, s_petAges.Length);

        return GameWords(book, $"GUI_ShopPetLevel{index}", s_petAges[index - 1]);
    }

    private static string SocketTextKey(string shape) => shape switch {
        "Star" => "Pet",
        "Power" => "PinSquarePip",
        "Shield" => "PinSquareShield",
        "Sword" => "PinSquareSword",
        _ => shape,
    };

    [GeneratedRegex(@"<[^>]*>|#\d+:(?!\$)")]
    private static partial Regex GameMarkup();

    /// <summary>A line of the game's own text without its colour and layout tags, or the fallback when the game has none.</summary>
    private static string GameWords(SpellBook book, string key, string fallback)
        => book.Text(key) is { Length: > 0 } text && GameMarkup().Replace(text, "").Trim() is { Length: > 0 } plain ? plain : fallback;

    private static string MarkName(SpellBook book, string key, string fallback) => key.Length > 0 ? GameWords(book, key, fallback) : fallback;

    // ---------------------------------------------------------------------
    // Words in the game's font
    // ---------------------------------------------------------------------

    /// <summary>
    /// Words painted in the game's tooltip font with its dark edge, wrapped to the tooltip's width; plain bold text in
    /// the same colour when the game's font isn't found.
    /// </summary>
    private Control GearText(string text, uint color, double size) {
        var font = _spellBook?.Font("WizardFancy.xml") ?? _spellBook?.Font("WizardNormal.xml");
        if (font is null) {
            return new TextBlock {
                Text = text, Foreground = new SolidColorBrush(Color.FromUInt32(color)), FontSize = size * 0.8, FontWeight = FontWeight.Bold,
                TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = GEAR_TIP_WIDTH - 30,
            };
        }

        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var line in WrapGameText(font, text, (float) size, (float) (GEAR_TIP_WIDTH - 30))) {
            if (PaintedText(font, line, color, size) is { } bitmap) {
                // Painted twice as big, so it stays sharp on a sharp screen.
                var image = new Image { Source = bitmap, Width = bitmap.PixelSize.Width / 2.0, Height = bitmap.PixelSize.Height / 2.0 };
                RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.HighQuality);
                stack.Children.Add(image);
            }
        }

        return stack;
    }

    private static List<string> WrapGameText(GlyphFont font, string text, float size, float room) {
        var scale = size / font.CellHeight;
        var lines = new List<string>();
        var current = "";
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries)) {
            var tried = current.Length == 0 ? word : current + " " + word;
            if (current.Length > 0 && font.Measure(tried, scale) > room) {
                lines.Add(current);
                current = word;
            }
            else {
                current = tried;
            }
        }

        if (current.Length > 0) {
            lines.Add(current);
        }

        return lines;
    }

    private Bitmap? PaintedText(GlyphFont font, string text, uint color, double size) {
        var key = (text, color, (int) Math.Round(size * 10));
        if (_gearText.TryGetValue(key, out var cached)) {
            return cached;
        }

        Bitmap? bitmap = null;
        try {
            var height = (float) size * 2;
            var scale = height / font.CellHeight;
            var outline = Math.Max(2f, height * 0.08f);
            // Room for the dark edge on the sides, and a little above and below so lines sit as close as the game's.
            var padX = (int) Math.Ceiling(outline) + 2;
            var padY = (int) Math.Ceiling(height * 0.1f) + 1;
            var width = (int) Math.Ceiling(font.Measure(text, scale)) + padX * 2;
            var tall = (int) Math.Ceiling(height) + padY * 2;
            var layer = new CardCanvas(width, tall);
            font.Draw(layer, text, padX, padY, scale, color);
            var canvas = new CardCanvas(width, tall);
            canvas.DrawLayer(layer, outline, 0xFF080A12);
            bitmap = ToBitmap(canvas.ToImage());
        }
        catch (Exception) {
            // Left out; the line shows without it.
        }

        if (_gearText.Count >= GEAR_TEXT_CACHE) {
            _gearText.Clear();
        }

        _gearText[key] = bitmap;

        return bitmap;
    }

    // ---------------------------------------------------------------------
    // The game's stat icons and marks
    // ---------------------------------------------------------------------

    // Each stat icon's picture in the game: one of its small text icons (MadlibIcons.xml) by token, or a picture by
    // file name. A full game folder has them in its GUI .wad files; a stat whose picture isn't found is drawn instead
    // in the game's colour for it (see GearIconStandIn).
    private static readonly Dictionary<string, string[]> s_gearIconPictures = new(StringComparer.OrdinalIgnoreCase) {
        ["health"] = ["Icon_Health.dds", "Icon_MaxHealth.dds", "Icon_Health_Small.dds"],
        ["mana"] = ["Icon_Mana.dds", "Icon_MaxMana.dds"],
        ["energy"] = ["Icon_Energy.dds", "Icon_MaxEnergy.dds"],
        ["accuracy"] = ["token:Accuracy_image", "Icon_Accuracy.dds"],
        ["damage"] = ["token:Damage_image", "Type_Damage.dds"],
        ["damageflat"] = ["token:Damage_Flat_image", "Type_Damage_Flat.dds"],
        ["resist"] = ["token:Resist_image", "Type_Resist.dds"],
        ["resistflat"] = ["token:Resist_Flat_image", "Type_Resist_Flat.dds"],
        ["pierce"] = ["token:Armor_Penetration_image", "Icon_Armor_Penetration.dds"],
        ["critical"] = ["token:CriticalRating_image", "Icon_CriticalRating.dds"],
        ["block"] = ["token:Block_image", "Icon_BlockRating.dds"],
        ["powerpip"] = ["token:PowerPips_image", "Type_PowerPips.dds"],
        ["shadowpip"] = ["token:ShadowPips_image", "Icon_Shadow_Pip.dds"],
        ["pip"] = ["token:Pips_image", "Type_Pip.dds"],
        ["outgoing"] = ["token:Outgoing_image", "Icon_Outgoing.dds"],
        ["incoming"] = ["token:Incoming_image", "Icon_Incoming.dds"],
        ["heal"] = ["token:Heal_image", "Type_Heal.dds"],
        ["stunresist"] = ["token:StunResist_image", "Type_Stun_Resist.dds"],
        ["archmastery"] = ["token:Archmastery_image", "Icon_Archmastery.dds"],
        ["pipconversion"] = ["Icon_PipConversion.dds", "Icon_Pip_Conversion.dds"],
        ["fishing"] = ["token:FishingSchoolIcon", "Icon_Fishing.dds"],
        ["speed"] = ["Icon_Speed.dds", "Icon_MountSpeed.dds", "Icon_Mount_Speed.dds"],
        ["strength"] = ["Icon_Pet_Strength.dds", "Icon_Strength.dds"],
        ["intellect"] = ["Icon_Pet_Intellect.dds", "Icon_Intellect.dds"],
        ["agility"] = ["Icon_Pet_Agility.dds", "Icon_Agility.dds"],
        ["will"] = ["Icon_Pet_Will.dds", "Icon_Will.dds"],
        ["power"] = ["Icon_Pet_Power.dds", "Icon_Power.dds"],
        ["happiness"] = ["Icon_Pet_Happiness.dds", "Icon_Happiness.dds"],
        ["lock"] = ["Icon_Lock.dds", "Icon_Locked.dds", "Icon_Socket_Locked.dds"],
    };

    // The game's globe pictures for health (red), mana (blue) and energy (green), tried before the pictures above.
    private static readonly Dictionary<string, string[][]> s_gearIconGlobes = new(StringComparer.OrdinalIgnoreCase) {
        ["health"] = [["HealthGlobe"], ["Health_Globe"], ["Globe", "Health"]],
        ["mana"] = [["ManaGlobe"], ["Mana_Globe"], ["Globe", "Mana"]],
        ["energy"] = [["EnergyGlobe"], ["Energy_Globe"], ["Globe", "Energy"]],
    };

    // When none of a stat's pictures above is in the game files, the first picture whose name holds all of one of
    // these word sets is used, before the drawn stand-in.
    private static readonly Dictionary<string, string[][]> s_gearIconSearch = new(StringComparer.OrdinalIgnoreCase) {
        ["strength"] = [["Pet", "Strength"], ["Icon", "Strength"]],
        ["intellect"] = [["Pet", "Intellect"], ["Icon", "Intellect"]],
        ["agility"] = [["Pet", "Agility"], ["Icon", "Agility"]],
        ["will"] = [["Pet", "Will"], ["Icon", "Will_"]],
        ["power"] = [["Pet", "Power"], ["Icon", "Power_"]],
        ["happiness"] = [["Pet", "Happiness"], ["Icon", "Happiness"]],
        ["shadowpip"] = [["Shadow", "Pip"]],
        ["speed"] = [["Icon", "Speed"]],
    };

    // The drawn stand-in for each stat icon: one of the app's icons in the colour the game gives that stat.
    private static readonly Dictionary<string, (string Icon, uint Color)> s_gearIconStandIns = new(StringComparer.OrdinalIgnoreCase) {
        ["health"] = ("heart", 0xFFE8302A),
        ["mana"] = ("drop", 0xFF3D86F2),
        ["energy"] = ("bolt", 0xFF5CCB3A),
        ["accuracy"] = ("target", 0xFFF2C53A),
        ["damage"] = ("hit", 0xFFF26A2A),
        ["damageflat"] = ("hit", 0xFFD0582A),
        ["resist"] = ("shield", 0xFFB9C4CF),
        ["resistflat"] = ("shield", 0xFF8C99A6),
        ["pierce"] = ("sword", 0xFFD9E0E6),
        ["critical"] = ("star", 0xFFF2C230),
        ["block"] = ("shield", 0xFF4F8FE0),
        ["powerpip"] = ("sparkle", 0xFFF2C230),
        ["shadowpip"] = ("sparkle", 0xFF9A62E0),
        ["pip"] = ("sparkle", 0xFFF4F0E0),
        ["outgoing"] = ("right", 0xFFE8E8E8),
        ["incoming"] = ("undo", 0xFFE8E8E8),
        ["heal"] = ("heart", 0xFFE8302A),
        ["stunresist"] = ("bolt", 0xFFF2D640),
        ["archmastery"] = ("ring", 0xFFB58AF0),
        ["pipconversion"] = ("repeat", 0xFFF2C230),
        ["fishing"] = ("drop", 0xFF52C8E8),
        ["speed"] = ("wing", 0xFFF4F4F4),
        ["strength"] = ("weight", 0xFFC9CED4),
        ["intellect"] = ("note", 0xFF5FA6F0),
        ["agility"] = ("wing", 0xFFF0E2C8),
        ["will"] = ("user", 0xFFF2C25A),
        ["power"] = ("target", 0xFFF2F2F2),
        ["happiness"] = ("sparkle", 0xFFF28AB0),
        ["lock"] = ("lock", 0xFFE0B040),
    };

    /// <summary>A stat icon, the game's own picture when it is in the game files, pointing at it says what it is.</summary>
    private Control GearIcon(string key, string tip, double size = 20) {
        Control icon;
        // Health, mana and energy use the game's globes first, shortest file name holding the words. Niduus's picks: the
        // HUD's liquid ball inside its glass globe, put together from the game files as the game's own HUD shows them.
        var picture = GlobePicture(key);
        picture ??= _spellBook is { } globeBook && s_gearIconGlobes.TryGetValue(key, out var globeWords)
            ? globeWords.SelectMany(words => globeBook.FindImages(words).Where(n => n.EndsWith(".dds", StringComparison.OrdinalIgnoreCase)).Take(1))
                .Select(GearPicture).FirstOrDefault(p => p is not null)
            : null;
        picture ??= s_gearIconPictures.TryGetValue(key, out var names) ? names.Select(GearPicture).FirstOrDefault(p => p is not null) : null;
        if (picture is null && _spellBook is { } book && s_gearIconSearch.TryGetValue(key, out var searches)) {
            picture = searches.SelectMany(words => book.FindImages(words).Where(n => n.EndsWith(".dds", StringComparison.OrdinalIgnoreCase)).Take(1))
                .Select(GearPicture).FirstOrDefault(p => p is not null);
        }
        if (picture is not null) {
            icon = new Image { Source = picture, Width = size, Height = size, Stretch = Stretch.Uniform };
        }
        else {
            var (name, color) = s_gearIconStandIns.TryGetValue(key, out var standIn) ? standIn : ("info", TIP_WHITE);
            icon = ManagerTheme.Icon(name, size, new SolidColorBrush(Color.FromUInt32(color)));
        }

        ToolTip.SetTip(icon, tip);

        return icon;
    }

    // The globe and the liquid in it for each, from the HUD pictures in Root.wad.
    private static readonly Dictionary<string, (string Glass, string Liquid)> s_globeParts = new(StringComparer.OrdinalIgnoreCase) {
        ["health"] = ("Health_Back.dds", "Health_Liquid.dds"),
        ["mana"] = ("Health_Back.dds", "Mana_Liquid.dds"),
        ["energy"] = ("Energy_Back.dds", "Energy_Liquid.dds"),
    };

    // Where the liquid sits behind the glass (out of 128), wide enough to fill the ball's sides and trimmed off the top, and over it
    // only the glass's shine and dark outline stay, so the colour is as lively as in the game.
    private const double GLOBE_LIQUID_WIDTH = 92 / 128.0;
    private const double GLOBE_LIQUID_HEIGHT = 72 / 128.0;
    private const double GLOBE_LIQUID_LEFT = 18 / 128.0;
    private const double GLOBE_LIQUID_TOP = 8 / 128.0;
    private const double GLOBE_MASK_FULL = 0.4;
    private const double GLOBE_SHINE_FROM = 215;
    private const double GLOBE_SHINE_SPAN = 35;
    private const double GLOBE_OUTLINE_DARK = 60;
    private const double GLOBE_DARK_SPAN = 35;

    /// <summary>A health, mana or energy globe: the liquid ball (the full frame of its animation) inside the glass; null without the game files.</summary>
    private Bitmap? GlobePicture(string key) {
        if (!s_globeParts.TryGetValue(key, out var parts) || _spellBook is not { } book) {
            return null;
        }

        var cacheKey = "globe:" + key;
        if (_gearPictures.TryGetValue(cacheKey, out var cached)) {
            return cached;
        }

        Bitmap? bitmap = null;
        try {
            if (book.Image(parts.Glass) is { } glass && book.Image(parts.Liquid) is { } liquid) {
                // Health full red, as the game shows it: the file's liquid fades to olive at the bottom, which the game
                // tints red.
                bitmap = ToBitmap(Globe(glass, key.Equals("health", StringComparison.OrdinalIgnoreCase) ? AllRed(liquid) : liquid));
            }
        }
        catch (Exception) {
            // The other pictures, or the drawn stand-in, show.
        }

        _gearPictures[cacheKey] = bitmap;

        return bitmap;
    }

    // Every orange, yellow or green pixel (hue about 11 to 141 degrees) turned red (356), its strength and brightness kept.
    private static GameImage AllRed(GameImage image) {
        var pixels = (byte[]) image.Pixels.Clone();
        for (var o = 0; o < pixels.Length; o += 4) {
            var (r, g, b) = (pixels[o] / 255.0, pixels[o + 1] / 255.0, pixels[o + 2] / 255.0);
            var max = Math.Max(r, Math.Max(g, b));
            var min = Math.Min(r, Math.Min(g, b));
            var chroma = max - min;
            if (chroma <= 0) {
                continue;
            }

            var hue = max == r ? 60 * (((g - b) / chroma) % 6) : max == g ? 60 * (((b - r) / chroma) + 2) : 60 * (((r - g) / chroma) + 4);
            if (hue < 0) {
                hue += 360;
            }

            if (hue is < 11 or > 141) {
                continue;
            }

            // Hue 356 at the same value and chroma: red full, blue a little, green at the bottom.
            const double RED_HUE = 356;
            var x = chroma * (1 - Math.Abs(((RED_HUE / 60) % 2) - 1));
            var (nr, ng, nb) = (chroma, 0.0, x);
            var m = max - chroma;
            pixels[o] = (byte) Math.Round((nr + m) * 255);
            pixels[o + 1] = (byte) Math.Round((ng + m) * 255);
            pixels[o + 2] = (byte) Math.Round((nb + m) * 255);
        }

        return new GameImage(image.Width, image.Height, pixels);
    }

    private static GameImage Globe(GameImage glass, GameImage liquid) {
        var (w, h) = (glass.Width, glass.Height);
        var pixels = new byte[w * h * 4];
        // The liquid picture is a 3 by 3 sheet of its sloshing; the first frame is the full ball.
        var (fw, fh) = (liquid.Width / 3, liquid.Height / 3);
        var (sw, sh) = ((int) Math.Round(GLOBE_LIQUID_WIDTH * w), (int) Math.Round(GLOBE_LIQUID_HEIGHT * h));
        var (left, top) = ((int) Math.Round(GLOBE_LIQUID_LEFT * w), (int) Math.Round(GLOBE_LIQUID_TOP * h));
        for (var y = 0; y < h; y++) {
            for (var x = 0; x < w; x++) {
                var o = ((y * w) + x) * 4;
                // The liquid first, only inside the glass's shape.
                double lr = 0, lg = 0, lb = 0, la = 0;
                var (lx, ly) = (x - left, y - top);
                if (lx >= 0 && ly >= 0 && lx < sw && ly < sh) {
                    var sx = ((lx + 0.5) * fw / sw) - 0.5;
                    var sy = ((ly + 0.5) * fh / sh) - 0.5;
                    var (x0, y0) = ((int) Math.Floor(sx), (int) Math.Floor(sy));
                    var (dx, dy) = (sx - x0, sy - y0);
                    double At(int px, int py, int k) {
                        px = Math.Clamp(px, 0, fw - 1);
                        py = Math.Clamp(py, 0, fh - 1);

                        return liquid.Pixels[((py * liquid.Width) + px) * 4 + k];
                    }

                    double Sample(int k) => (At(x0, y0, k) * (1 - dx) * (1 - dy)) + (At(x0 + 1, y0, k) * dx * (1 - dy))
                                            + (At(x0, y0 + 1, k) * (1 - dx) * dy) + (At(x0 + 1, y0 + 1, k) * dx * dy);

                    (lr, lg, lb) = (Sample(0), Sample(1), Sample(2));
                    // Solid inside the globe (the glass's milky body is only part opaque).
                    la = Sample(3) / 255.0 * Math.Clamp(glass.Pixels[o + 3] / 255.0 / GLOBE_MASK_FULL, 0, 1);
                }

                // Then the glass in front: its dark outline as it is, its milky body thinner over the liquid.
                var (gr, gg, gb) = (glass.Pixels[o], (double) glass.Pixels[o + 1], (double) glass.Pixels[o + 2]);
                var ga = glass.Pixels[o + 3] / 255.0;
                // Over the liquid only the glass's shine and its dark outline stay.
                var lum = (gr + gg + gb) / 3;
                var shine = Math.Clamp((lum - GLOBE_SHINE_FROM) / GLOBE_SHINE_SPAN, 0, 1);
                shine = shine * shine * (3 - (2 * shine));
                var dark = Math.Clamp((GLOBE_OUTLINE_DARK - lum) / GLOBE_DARK_SPAN, 0, 1);
                ga *= 1 - (la * (1 - Math.Max(shine, dark)));

                var oa = ga + (la * (1 - ga));
                if (oa <= 0) {
                    continue;
                }

                pixels[o] = (byte) Math.Clamp(Math.Round(((gr * ga) + (lr * la * (1 - ga))) / oa), 0, 255);
                pixels[o + 1] = (byte) Math.Clamp(Math.Round(((gg * ga) + (lg * la * (1 - ga))) / oa), 0, 255);
                pixels[o + 2] = (byte) Math.Clamp(Math.Round(((gb * ga) + (lb * la * (1 - ga))) / oa), 0, 255);
                pixels[o + 3] = (byte) Math.Clamp(Math.Round(oa * 255), 0, 255);
            }
        }

        return new GameImage(w, h, pixels);
    }

    /// <summary>A picture from the game files by file name (or "token:" and a text icon's name), shown small; null when not there.</summary>
    private Bitmap? GearPicture(string? name) {
        if (string.IsNullOrEmpty(name) || _spellBook is not { } book) {
            return null;
        }

        if (_gearPictures.TryGetValue(name, out var cached)) {
            return cached;
        }

        Bitmap? bitmap = null;
        try {
            var file = name.StartsWith("token:", StringComparison.Ordinal) ? book.TokenIcon(name[6..]) : name;
            if (book.Image(file) is { } image) {
                bitmap = ToBitmap(image);
            }
        }
        catch (Exception) {
            // The drawn stand-in shows.
        }

        _gearPictures[name] = bitmap;

        return bitmap;
    }

    /// <summary>A socket's shape, drawn as the game outlines it.</summary>
    private static Control SocketShape(string shape, double size = 18) {
        var data = shape switch {
            "Square" => "M3 3h14v14H3z",
            "Circle" => "M10 2a8 8 0 1 0 0.01 0z",
            "Triangle" => "M10 2l8.5 15h-17z",
            "Tear" => "M10 2C10 2 3.5 9.5 3.5 13a6.5 6.5 0 0 0 13 0C16.5 9.5 10 2 10 2z",
            "Star" => "M10 1.5l2.5 5.4 5.9.7-4.4 4 1.2 5.9L10 14.6l-5.2 2.9 1.2-5.9-4.4-4 5.9-.7z",
            _ => "",
        };
        if (data.Length == 0) {
            var icon = shape switch { "Power" => "sparkle", "Shield" => "shield", "Sword" => "sword", _ => "square" };

            return ManagerTheme.Icon(icon, size, new SolidColorBrush(Color.FromRgb(236, 236, 236)));
        }

        return new Avalonia.Controls.Shapes.Path {
            Data = Geometry.Parse(data), Width = size, Height = size, Stretch = Stretch.Uniform,
            Stroke = Brushes.White, StrokeThickness = 1.6, Fill = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)),
        };
    }

    /// <summary>
    /// A mark from the bottom of the tooltip (No Auction, Crowns Only, No Sell and the rest), with its meaning in plain
    /// words when pointed at. The game's picture is used when the game files have one named for the mark; otherwise it is
    /// drawn the way the game draws it: the thing it is about, struck through in red, and the green G for Crowns.
    /// </summary>
    private Control GearMark(string flag, double size) {
        var (_, key, fallback, words) = GearMarks.MARKS.FirstOrDefault(m => m.Flag == flag);
        var name = _spellBook is { } book ? MarkName(book, key ?? "", fallback ?? flag) : fallback ?? flag;
        var tip = $"{name}: {words}";

        if (!_gearMarkPictures.TryGetValue(flag, out var found)) {
            found = _spellBook?.FindImages(flag).FirstOrDefault(n => n.StartsWith("Icon", StringComparison.OrdinalIgnoreCase));
            _gearMarkPictures[flag] = found;
        }

        var picture = GearPicture(found);
        Control mark;
        if (picture is not null) {
            mark = new Image { Source = picture, Width = size, Height = size, Stretch = Stretch.Uniform };
        }
        else if (flag == "CrownsOnly") {
            mark = new Panel {
                Width = size, Height = size,
                Children = {
                    new TextBlock {
                        Text = "G", FontSize = size * 0.95, FontWeight = FontWeight.Black, Foreground = new SolidColorBrush(Color.FromRgb(10, 40, 12)),
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(1.5, 1.5, 0, 0),
                    },
                    new TextBlock {
                        Text = "G", FontSize = size * 0.95, FontWeight = FontWeight.Black, Foreground = new SolidColorBrush(Color.FromRgb(62, 214, 72)),
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    },
                },
            };
        }
        else {
            var (icon, color, struck) = flag switch {
                "NoAuction" => ("gavel", 0xFFE0A050u, true),
                "NoSell" => ("coin", 0xFFF2C53Au, true),
                "NoTrade" => ("swap", 0xFFE8E8E8u, true),
                "NoGift" => ("gift", 0xFFE070B0u, true),
                "NoBank" => ("home", 0xFFC8B090u, true),
                "NoDrop" => ("trash", 0xFFC0C8D0u, true),
                "NoDye" => ("drop", 0xFF60B0F0u, true),
                "NoShatter" => ("sparkle", 0xFF80D8F0u, true),
                "NoHatchmaking" => ("paw", 0xFFE0C090u, true),
                "NoPVP" => ("swords", 0xFFE0E0E0u, true),
                "PVPOnly" => ("swords", 0xFFF2C53Au, false),
                "NoCombat" => ("sword", 0xFFE0E0E0u, true),
                "ArenaPointsOnly" => ("card", 0xFFF2C53Au, false),
                "Retired" => ("hourglass", 0xFFB0B8C0u, false),
                _ => ("info", 0xFFE0E0E0u, false),
            };
            var panel = new Panel { Width = size, Height = size };
            panel.Children.Add(ManagerTheme.Icon(icon, size * 0.82, new SolidColorBrush(Color.FromUInt32(color))));
            if (struck) {
                panel.Children.Add(ManagerTheme.Icon("ban", size, new SolidColorBrush(Color.FromRgb(232, 40, 30))));
            }

            foreach (var child in panel.Children) {
                child.HorizontalAlignment = HorizontalAlignment.Center;
                child.VerticalAlignment = VerticalAlignment.Center;
            }

            mark = panel;
        }

        ToolTip.SetTip(mark, tip);

        return mark;
    }

}
