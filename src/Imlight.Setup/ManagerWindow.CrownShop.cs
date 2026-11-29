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
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;

namespace Imlight.Setup;

/// <summary>
/// The Crown Shop card on the Game Rules page: one Shop items list (each item's own crowns and gold price, hidden or
/// not, on the Featured tab or not, and a sale of one's own with the normal price crossed out, for some hours or days
/// or for good) and a Crowns Rewards event (spend crowns in
/// the shop, reach a tier, get its item). The app writes crown-shop.json next to the server; the server reads it within
/// a second, and the shop shows the change the next time it is opened.
/// </summary>
internal sealed partial class ManagerWindow {

    private const string CROWN_SHOP_FILE = "crown-shop.json";
    private const int CROWN_SEARCH_RESULTS = 8;

    private sealed class ShopEntry {
        internal string Id = "";
        internal int Crowns;
        internal int Gold;
        internal bool Hidden;
        internal bool Featured;
        internal bool OnSale;
        internal int SaleCrowns;
        internal int SaleGold;
        internal int Days;
        internal int Hours;
        internal DateTime? Until;
    }

    private sealed class ShopTier {
        internal int Crowns = 1000;
        internal string Id = "";
        internal int Count = 1;
    }

    private readonly List<ShopEntry> _shopItems = [];
    private readonly List<ShopTier> _rewardTiers = [];
    private readonly StackPanel _shopRows = new() { Spacing = 10 };
    private readonly StackPanel _tierRows = new() { Spacing = 6 };
    private readonly ToggleSwitch _rewardsOn = new() { OnContent = "On", OffContent = "Off" };
    private readonly TextBox _rewardsName = new() { Width = 300, Text = "Crowns Rewards" };
    private readonly NumericUpDown _rewardsDays = new() { Minimum = 0, Maximum = 365, Increment = 1, FormatString = "0", Width = 110 };
    private readonly NumericUpDown _rewardsHours = new() { Minimum = 0, Maximum = 23, Increment = 1, FormatString = "0", Width = 110 };
    private readonly TextBlock _rewardsLeft = Sub("");
    private DateTime? _rewardsStarted;
    private DateTime? _rewardsUntil;

    private string CrownShopPath => Path.Combine(_manager.ServerFolder, CROWN_SHOP_FILE);

    private Control CrownShopCard() {
        LoadCrownShop();

        var itemSearch = CrownItemSearch("Search an item to add, by name or ID", id => {
            if (_shopItems.Any(e => e.Id == id)) {
                Say("That item is already in the list.");
                return Task.CompletedTask;
            }

            _shopItems.Add(new ShopEntry { Id = id });
            RenderShopItems();
            Say("Set what you want for it, then press Save shop items.");

            return Task.CompletedTask;
        });

        _rewardsOn.IsCheckedChanged += (_, _) => RenderRewardsLeft();

        RenderShopItems();
        RenderTiers();
        RenderRewardsLeft();
        var ticker = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        ticker.Tick += (_, _) => RenderRewardsLeft();
        ticker.Start();

        return Shut(Fold("bag", "Server", "Crown Shop",
            "Your own prices, hidden items, the Featured tab, sales and Crowns Rewards. Changes count at once, with no " +
            "restart: the shop shows them the next time it is opened.",
            Heading("Shop items"),
            Sub("Add an item to set it up. Price: your own crowns and gold price for good, with no SALE sticker; 0 keeps " +
                "the shop's price. Hidden: it leaves the shop and can't be bought. Featured: it also shows on the " +
                "Featured tab, in this list's order. On sale: a sale price with the normal price crossed out and a SALE " +
                "sticker, for some days and hours from when you save (0 and 0 keeps it on for good). An item the shop " +
                "doesn't sell is added to it. Remove takes an item back to how the shop has it."),
            _shopRows,
            itemSearch,
            Row(Action(Primary("Save shop items"), () => SaveCrownShopAsync("Items"))),
            WithMargin(Heading("Crowns Rewards"), new Thickness(0, 12, 0, 0)),
            Sub("While it is on, the crowns each account spends in the shop add up, and each tier it reaches gives that " +
                "item once. Turning it on again with Start new starts everyone at 0. Wizards are told where they stand " +
                "when they open the shop and after each buy."),
            SwitchRow("Crowns Rewards", _rewardsOn),
            Row(new TextBlock { Text = "Name", VerticalAlignment = VerticalAlignment.Center }, _rewardsName),
            Row(new TextBlock { Text = "Lasts", VerticalAlignment = VerticalAlignment.Center }, _rewardsDays,
                new TextBlock { Text = "days", VerticalAlignment = VerticalAlignment.Center }, _rewardsHours,
                new TextBlock { Text = "hours (0 and 0: until you turn it off)", VerticalAlignment = VerticalAlignment.Center }),
            _rewardsLeft,
            _tierRows,
            CrownItemSearch("Search a reward item for a new tier, by name or ID", id => {
                var next = (_rewardTiers.Count == 0 ? 0 : _rewardTiers.Max(t => t.Crowns)) + 1000;
                _rewardTiers.Add(new ShopTier { Id = id, Crowns = next });
                RenderTiers();

                return Task.CompletedTask;
            }),
            Row(Action(Primary("Save Crowns Rewards"), () => SaveCrownShopAsync("Rewards", newEvent: false)),
                Action(Plain("Start new (everyone at 0)"), () => SaveCrownShopAsync("Rewards", newEvent: true)))));
    }

    /// <summary>A search box over the server's item list, each match with a button that picks it.</summary>
    private Control CrownItemSearch(string watermark, Func<string, Task> picked) {
        var search = new TextBox { Watermark = watermark, Width = 520, HorizontalAlignment = HorizontalAlignment.Left };
        var results = new StackPanel { Spacing = 2 };
        var delay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        delay.Tick += (_, _) => {
            delay.Stop();
            results.Children.Clear();
            var query = (search.Text ?? "").Trim();
            if (query.Length < 2) {
                return;
            }

            var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var matches = DropCatalog().Where(i => i.Kind == "Item"
                    && (i.Id == query || words.All(w => i.Name.Contains(w, StringComparison.OrdinalIgnoreCase))))
                .OrderBy(i => !i.Name.Equals(query, StringComparison.OrdinalIgnoreCase)).ThenBy(i => i.Name.Length)
                .Take(CROWN_SEARCH_RESULTS).ToList();
            if (matches.Count == 0) {
                results.Children.Add(Sub(DropCatalog().Count == 0
                    ? "The item list isn't ready yet: start the server once, then search again."
                    : "No item has that name. Try fewer words or the item's ID."));
            }

            foreach (var item in matches) {
                results.Children.Add(Row(DropIcon(item.Id, 26),
                    new TextBlock { Text = $"{item.Name} ({item.Id})", VerticalAlignment = VerticalAlignment.Center },
                    Action(Plain("Add"), async () => {
                        search.Text = "";
                        results.Children.Clear();
                        await picked(item.Id);
                    })));
            }
        };
        search.TextChanged += (_, _) => {
            delay.Stop();
            delay.Start();
        };

        return new StackPanel { Spacing = 4, Children = { search, results } };
    }

    private string CrownItemName(string id) => CatalogItem(id)?.Name is { Length: > 0 } name ? $"{name} ({id})" : $"Item {id}";

    private void RenderShopItems() {
        _shopRows.Children.Clear();
        if (_shopItems.Count == 0) {
            _shopRows.Children.Add(Sub("No items yet: the shop sells everything at its own prices."));
        }

        for (var i = 0; i < _shopItems.Count; i++) {
            _shopRows.Children.Add(ShopItemRow(_shopItems[i], i));
        }
    }

    private Control ShopItemRow(ShopEntry entry, int index) {
        static TextBlock Label(string text) => new() { Text = text, VerticalAlignment = VerticalAlignment.Center };
        NumericUpDown Number(int value, int max, int step, int width, Action<int> changed) {
            var box = new NumericUpDown { Minimum = 0, Maximum = max, Increment = step, FormatString = "0", Width = width, Value = value };
            box.ValueChanged += (_, _) => changed((int) (box.Value ?? 0));

            return box;
        }
        CheckBox Tick(string text, bool value, Action<bool> changed) {
            var tick = new CheckBox { Content = text, IsChecked = value, Margin = new Thickness(0, 0, 16, 0) };
            tick.IsCheckedChanged += (_, _) => {
                changed(tick.IsChecked == true);
                RenderShopItems();
            };

            return tick;
        }

        var name = Label(CrownItemName(entry.Id));
        name.Width = 360;
        if (entry.Hidden) {
            name.Opacity = 0.5;
        }

        var rows = new StackPanel {
            Spacing = 4,
            Children = {
                Row(DropIcon(entry.Id, 26), name,
                    Action(Plain("Up"), () => MoveShopItem(index, -1)),
                    Action(Plain("Down"), () => MoveShopItem(index, 1)),
                    Danger(Action(Plain("Remove"), () => {
                        _shopItems.Remove(entry);
                        RenderShopItems();
                        Say("Removed from the list. Press Save shop items to put it back the way the shop has it.");

                        return Task.CompletedTask;
                    }))),
                Row(Tick("Hidden from the shop", entry.Hidden, on => entry.Hidden = on),
                    Tick("Featured tab", entry.Featured, on => entry.Featured = on),
                    Tick("On sale", entry.OnSale, on => {
                        entry.OnSale = on;
                        entry.Until = null;
                    })),
            },
        };
        if (entry.Hidden) {
            rows.Children.Add(Sub("Hidden: players don't see it in the shop and can't buy it."));
            return rows;
        }

        rows.Children.Add(Row(Label("Price"), Label("Crowns"), Number(entry.Crowns, 1_000_000, 50, 130, v => entry.Crowns = v),
            Label("Gold"), Number(entry.Gold, 100_000_000, 100, 150, v => entry.Gold = v),
            Label("(0 keeps the shop's price)")));
        if (!entry.OnSale) {
            return rows;
        }

        void LengthChanged() {
            // A new length counts from the next Save shop items.
            entry.Until = null;
        }
        rows.Children.Add(Row(Label("Sale"), Label("Crowns"), Number(entry.SaleCrowns, 1_000_000, 50, 130, v => entry.SaleCrowns = v),
            Label("Gold"), Number(entry.SaleGold, 100_000_000, 100, 150, v => entry.SaleGold = v),
            Label("Lasts"), Number(entry.Days, 365, 1, 110, v => {
                entry.Days = v;
                LengthChanged();
            }),
            Label("days"), Number(entry.Hours, 23, 1, 110, v => {
                entry.Hours = v;
                LengthChanged();
            }),
            Label("hours")));
        rows.Children.Add(Sub(entry.Until is { } until
            ? until > DateTime.UtcNow ? $"Sale ends {until.ToLocalTime():g}." : "Sale ended."
            : entry.Days + entry.Hours > 0 ? "The sale starts when you press Save shop items." : "Sale on for good."));

        return rows;
    }

    private Task MoveShopItem(int index, int by) {
        var to = index + by;
        if (to < 0 || to >= _shopItems.Count) {
            return Task.CompletedTask;
        }

        (_shopItems[index], _shopItems[to]) = (_shopItems[to], _shopItems[index]);
        RenderShopItems();

        return Task.CompletedTask;
    }

    private void RenderTiers() {
        _tierRows.Children.Clear();
        if (_rewardTiers.Count == 0) {
            _tierRows.Children.Add(Sub("No tiers yet. Search a reward item below to add one."));
        }

        foreach (var tier in _rewardTiers.OrderBy(t => t.Crowns).ToList()) {
            var crowns = new NumericUpDown { Minimum = 1, Maximum = 10_000_000, Increment = 500, FormatString = "0", Width = 140, Value = tier.Crowns };
            var count = new NumericUpDown { Minimum = 1, Maximum = 100, Increment = 1, FormatString = "0", Width = 100, Value = tier.Count };
            crowns.ValueChanged += (_, _) => tier.Crowns = (int) (crowns.Value ?? 1);
            count.ValueChanged += (_, _) => tier.Count = (int) (count.Value ?? 1);
            _tierRows.Children.Add(Row(new TextBlock { Text = "Spend", VerticalAlignment = VerticalAlignment.Center }, crowns,
                new TextBlock { Text = "crowns, get", VerticalAlignment = VerticalAlignment.Center }, count,
                DropIcon(tier.Id, 26), new TextBlock { Text = CrownItemName(tier.Id), VerticalAlignment = VerticalAlignment.Center },
                Danger(Action(Plain("Remove"), () => {
                    _rewardTiers.Remove(tier);
                    RenderTiers();

                    return Task.CompletedTask;
                }))));
        }
    }

    private void RenderRewardsLeft() {
        if (_rewardsOn.IsChecked != true || _rewardsStarted is null) {
            _rewardsLeft.Text = _rewardsOn.IsChecked == true ? "Press Save Crowns Rewards to start it." : "";
            return;
        }

        if (_rewardsUntil is not { } until) {
            _rewardsLeft.Text = $"On since {_rewardsStarted.Value.ToLocalTime():g}, until you turn it off.";
            return;
        }

        var left = until - DateTime.UtcNow;
        _rewardsLeft.Text = left <= TimeSpan.Zero ? "It has ended."
            : $"On since {_rewardsStarted.Value.ToLocalTime():g}: {(int) left.TotalDays}d {left.Hours}h {left.Minutes}m {left.Seconds}s left.";
    }

    private void LoadCrownShop() {
        _shopItems.Clear();
        _rewardTiers.Clear();
        try {
            if (!File.Exists(CrownShopPath) || JsonNode.Parse(File.ReadAllText(CrownShopPath)) is not JsonObject root) {
                return;
            }

            ShopEntry EntryFor(string id) {
                var entry = _shopItems.FirstOrDefault(e => e.Id == id);
                if (entry is null) {
                    entry = new ShopEntry { Id = id };
                    _shopItems.Add(entry);
                }

                return entry;
            }

            foreach (var item in (root["Items"] as JsonArray ?? []).OfType<JsonObject>()) {
                var entry = EntryFor(item["TemplateId"]?.ToString() ?? "");
                entry.Crowns = item["Crowns"]?.GetValue<int>() ?? 0;
                entry.Gold = item["Gold"]?.GetValue<int>() ?? 0;
                entry.Hidden = item["Hidden"]?.GetValue<bool>() == true;
            }

            foreach (var id in (root["Featured"] as JsonArray ?? []).OfType<JsonValue>()) {
                EntryFor(id.ToString()).Featured = true;
            }

            foreach (var sale in (root["Sales"] as JsonArray ?? []).OfType<JsonObject>()) {
                var entry = EntryFor(sale["TemplateId"]?.ToString() ?? "");
                entry.OnSale = true;
                entry.SaleCrowns = sale["Crowns"]?.GetValue<int>() ?? 0;
                entry.SaleGold = sale["Gold"]?.GetValue<int>() ?? 0;
                entry.Days = sale["Days"]?.GetValue<int>() ?? 0;
                entry.Hours = sale["Hours"]?.GetValue<int>() ?? 0;
                entry.Until = Time(sale["Until"]);
            }

            if (root["Rewards"] is JsonObject rewards) {
                _rewardsOn.IsChecked = rewards["On"]?.GetValue<bool>() == true;
                _rewardsName.Text = rewards["Name"]?.GetValue<string>() ?? "Crowns Rewards";
                _rewardsDays.Value = rewards["Days"]?.GetValue<int>() ?? 0;
                _rewardsHours.Value = rewards["Hours"]?.GetValue<int>() ?? 0;
                _rewardsStarted = Time(rewards["StartedAt"]);
                _rewardsUntil = Time(rewards["Until"]);
                foreach (var tier in (rewards["Tiers"] as JsonArray ?? []).OfType<JsonObject>()) {
                    _rewardTiers.Add(new ShopTier {
                        Crowns = tier["Crowns"]?.GetValue<int>() ?? 0,
                        Id = tier["TemplateId"]?.ToString() ?? "",
                        Count = tier["Count"]?.GetValue<int>() ?? 1,
                    });
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException) {
            Say($"Could not read the Crown Shop settings: {ex.Message}", isError: true);
        }
    }

    private static DateTime? Time(JsonNode? node)
        => node?.GetValue<string>() is { } text && DateTime.TryParse(text, null, System.Globalization.DateTimeStyles.RoundtripKind, out var at)
            ? at.ToUniversalTime() : null;

    private async Task SaveCrownShopAsync(string what, bool newEvent = false) {
        var now = DateTime.UtcNow;
        if (what == "Items") {
            foreach (var sale in _shopItems.Where(e => e.OnSale && e.Until is null && e.Days + e.Hours > 0)) {
                sale.Until = now + TimeSpan.FromDays(sale.Days) + TimeSpan.FromHours(sale.Hours);
            }
        }

        if (what == "Rewards") {
            var on = _rewardsOn.IsChecked == true;
            if (on && _rewardTiers.Count == 0) {
                throw new PanelException("Add at least one tier: search a reward item under the tiers.");
            }

            // Turning it on (or Start new) starts a new event; saving while on keeps everyone's progress.
            if (on && (newEvent || _rewardsStarted is null)) {
                _rewardsStarted = now;
                _rewardsUntil = null;
            }
            if (on) {
                var length = TimeSpan.FromDays((double) (_rewardsDays.Value ?? 0)) + TimeSpan.FromHours((double) (_rewardsHours.Value ?? 0));
                _rewardsUntil = length > TimeSpan.Zero ? _rewardsStarted + length : null;
            }
            else {
                _rewardsStarted = null;
                _rewardsUntil = null;
            }
        }

        var items = _shopItems.Where(e => ulong.TryParse(e.Id, out _)).ToList();
        var root = new JsonObject {
            ["Items"] = new JsonArray([.. items.Select(e => (JsonNode) new JsonObject {
                ["TemplateId"] = ulong.Parse(e.Id),
                ["Crowns"] = e.Crowns,
                ["Gold"] = e.Gold,
                ["Hidden"] = e.Hidden,
            })]),
            ["Featured"] = new JsonArray([.. items.Where(e => e.Featured && !e.Hidden).Select(e => (JsonNode) ulong.Parse(e.Id))]),
            ["Sales"] = new JsonArray([.. items.Where(e => e.OnSale && !e.Hidden).Select(e => (JsonNode) new JsonObject {
                ["TemplateId"] = ulong.Parse(e.Id),
                ["Crowns"] = e.SaleCrowns,
                ["Gold"] = e.SaleGold,
                ["Days"] = e.Days,
                ["Hours"] = e.Hours,
                ["Until"] = e.Until?.ToString("o"),
            })]),
            ["Rewards"] = new JsonObject {
                ["On"] = _rewardsOn.IsChecked == true,
                ["Name"] = string.IsNullOrWhiteSpace(_rewardsName.Text) ? "Crowns Rewards" : _rewardsName.Text.Trim(),
                ["Days"] = (int) (_rewardsDays.Value ?? 0),
                ["Hours"] = (int) (_rewardsHours.Value ?? 0),
                ["StartedAt"] = _rewardsStarted?.ToString("o"),
                ["Until"] = _rewardsUntil?.ToString("o"),
                ["Tiers"] = new JsonArray([.. _rewardTiers.Where(t => ulong.TryParse(t.Id, out _)).OrderBy(t => t.Crowns)
                    .Select(t => (JsonNode) new JsonObject { ["Crowns"] = t.Crowns, ["TemplateId"] = ulong.Parse(t.Id), ["Count"] = t.Count })]),
            },
        };

        Directory.CreateDirectory(_manager.ServerFolder);
        var temp = $"{CrownShopPath}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllTextAsync(temp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, CrownShopPath, overwrite: true);
        if (what == "Items") {
            RenderShopItems();
        }
        RenderRewardsLeft();
        Say(what switch {
            "Items" => "Saved the shop items. The shop shows them the next time it is opened.",
            _ => _rewardsOn.IsChecked == true ? "Saved Crowns Rewards. It is on." : "Saved Crowns Rewards. It is off.",
        });
    }

}
