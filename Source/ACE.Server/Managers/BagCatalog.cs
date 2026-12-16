using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;

using ACE.Database;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Controllers;
using ACE.Server.Entity;
using ACE.Server.Managers.WeaponScaling;
using ACE.Server.Managers.ZoneControl;
using ACE.Server.Managers.ZoneScaling;

namespace ACE.Server.Managers
{
    /// <summary>
    /// The Salvage Bag catalogue for plugins (owner 2026-12-15: "Let the plugin handle everything, build the catalog - have catalog display
    /// the real odds"). A plugin that simulates bags reads every number it needs from here instead of carrying its own copy: the bags
    /// (names, icons, what each does), and per tier the weapon card and armour line ranges and add chances, the property limits, the grade
    /// odds, the Jinx chance, the trait weights and sizes, Tempering and Madness, the Crushing Blow crit bonus, the drop odds, and the Rare
    /// bag limits. Every number a bag uses is read through the same functions the bags themselves call (the tier Default,
    /// GearEssences.TierDefaultProfile), at full precision. The drop odds are the tier Default's: a zone can author its own bag odds and
    /// weights, and with Zone Control off no bag drops (drops is then empty; the bag list stays). What a bag DOES stays the plugin's code.
    ///
    /// The answer is JSON (schema <see cref="Schema"/>) with a version: the first 16 hex digits of its SHA-256, so a plugin keeps its copy
    /// and fetches again only when the version changes. Built on demand and kept for <see cref="CacheFor"/>: setting changes show within it.
    /// Plugins ask through /bagcatalog (BagCatalogCommands).
    /// </summary>
    public static class BagCatalog
    {
        public const int Schema = 1;

        /// <summary>How long one build is served. A build reads 15 tier profiles; a setting change shows within this.</summary>
        internal static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(1);

        /// <summary>While rebuilds keep failing, the last good build is served up to this old; past it the plugins are told the
        /// catalogue is not available rather than given old numbers as current ones.</summary>
        internal static readonly TimeSpan StaleFor = TimeSpan.FromMinutes(5);

        /// <summary>After a failed build, no new one starts for this long.</summary>
        internal static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(15);

        /// <summary>How long an ask with nothing built yet waits for the first build.</summary>
        internal static readonly TimeSpan FirstBuildWait = TimeSpan.FromSeconds(20);

        private static readonly log4net.ILog log = log4net.LogManager.GetLogger(typeof(BagCatalog));
        private static readonly object Sync = new();
        private static Built cache;            // the last good build
        private static long cacheAtMs;         // when it was built, Environment.TickCount64 (elapsed time: a clock change can't stretch it)
        private static long? failedAtMs;       // the last failed build, null after a good one
        private static Task building;          // the one build running, null when none

        public sealed record Built(string Json, string Version);

        /// <summary>
        /// The current catalogue, or null when there is none to give (nothing built yet within <see cref="FirstBuildWait"/>, or the last
        /// good one is older than <see cref="StaleFor"/>). One build runs at a time, off the asker's thread and outside the lock; an
        /// expired one is served while its rebuild runs (the next ask gets the new one), as the T11 guide does.
        /// </summary>
        public static async Task<Built> GetAsync()
        {
            Task waitFor;
            lock (Sync)
            {
                var now = Environment.TickCount64;
                if (cache != null && now - cacheAtMs < (long)CacheFor.TotalMilliseconds)
                    return cache;
                var coolingDown = failedAtMs is long f && now - f < (long)RetryAfter.TotalMilliseconds;
                if (building == null && !coolingDown)
                    building = Task.Run(BuildOnce);
                if (cache != null && now - cacheAtMs < (long)StaleFor.TotalMilliseconds)
                    return cache;
                waitFor = building;
            }
            if (waitFor != null)
                await Task.WhenAny(waitFor, Task.Delay(FirstBuildWait)).ConfigureAwait(false);
            lock (Sync)
                return cache != null && Environment.TickCount64 - cacheAtMs < (long)StaleFor.TotalMilliseconds ? cache : null;
        }

        private static void BuildOnce()
        {
            // the bag texts format their numbers with the thread's culture: a pool thread has the host's, not the server's en-US
            var culture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
                var json = AsciiOnly(Serialize(Build()));
                var built = new Built(json, VersionOf(json));
                lock (Sync) { cache = built; cacheAtMs = Environment.TickCount64; failedAtMs = null; }
            }
            catch (Exception ex)
            {
                log.Error($"[BagCatalog] build failed: {ex}");
                lock (Sync) failedAtMs = Environment.TickCount64;
            }
            finally
            {
                CultureInfo.CurrentCulture = culture;
                lock (Sync) building = null;
            }
        }

        /// <summary>The version a plugin compares: the first 16 hex digits of the JSON's SHA-256. Pure.</summary>
        internal static string VersionOf(string json)
            => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json ?? ""))).Substring(0, 16).ToLowerInvariant();

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            // the plugins' readers are small: keep "+" and the like as they are (the default encoder writes them as escapes)
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        internal static string Serialize(object o) => JsonSerializer.Serialize(o, JsonOptions);

        /// <summary>Client text is 7-bit ASCII: anything above it (only ever inside a JSON string) becomes a \uXXXX escape. Pure.</summary>
        internal static string AsciiOnly(string json)
        {
            if (json == null || json.All(c => c < 128))
                return json;
            var sb = new StringBuilder(json.Length + 16);
            foreach (var c in json)
                if (c < 128) sb.Append(c);
                else sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        /// <summary>A number JSON can carry: NaN or Infinity (one bad setting) would fail the whole answer.</summary>
        private static double? N(double v) => double.IsFinite(v) ? v : null;

        // ---- the catalogue ------------------------------------------------------------------------------------------------

        private static object Build()
        {
            ZoneControlManager.EnsureLoaded();
            var zcOn = ServerConfig.zonecontrol_enabled.Value;   // read once: bags drop, and Crushing Blow gets its bonus, only with it on
            var tiers = new List<object>();
            var lastText = new Dictionary<uint, string>();   // a bag's text is sent only where it differs from the tier before
            for (var t = TierHitGate.MinGatedVariation; t <= ZoneRare.MaxTier; t++)
            {
                var def = ZoneControlManager.GetAnchoredDefaultProfile(t);   // one snapshot per tier: its Stats and its profile agree
                if (def == null)
                    continue;   // a tier with no Default drops nothing a bag works on
                tiers.Add(TierBlock(t, GearEssences.TierDefaultProfile(t, def), def.Stats, zcOn, lastText));
            }

            return new
            {
                schema = Schema,
                gradeMax = ZoneStatResolver.GradeMax,
                overMaxCeiling = ZoneStatResolver.GradeOverMaxCeiling,
                // Weapon Grade sub-grades, best first: a quality at or above min has that grade; mid = where Tempering lands
                subGrades = WeaponScalingManager.SubGradeBands.Select(b => new { grade = b.Grade, min = b.QMin, mid = b.QMid }).ToList(),
                cards = ZoneStatResolver.WeaponSpecials.Select(c => new
                {
                    key = c.Key,
                    name = c.Name,
                    role = c.Role.ToString().ToLowerInvariant(),   // key / filler / fixed: what the bags may do with it
                    lo = N(c.Band?.Lo ?? 0), hi = N(c.Band?.Hi ?? 0),   // the hard limits, past any range
                    multiplier = c.DisplayIsMultiplier,
                    overMaxCeiling = c == ZoneStatResolver.SpecBite ? N(ZoneStatResolver.BiteOverMaxCeiling) : null,
                }).ToList(),
                traits = WeaponTraits.All.Select(tr => new { key = tr.Key, name = tr.Name, flag = (int)tr.Flag, jinx = tr.IsBane }).ToList(),
                lines = ZoneModifiers.AllDefs.Where(d => d != null && d.Class != ZoneModifiers.ModifierClass.None && !d.SlotSpecial)
                    .Select(d => new
                    {
                        key = d.Key,
                        name = d.Name,
                        format = d.ValFmt,
                        always = d.Class == ZoneModifiers.ModifierClass.Always,
                        chase = GearEssences.IsChase(d),          // rerolled and locked by bags, never added or removed
                        bags = !GearEssences.IsProtected(d),      // a bag may touch it at all
                    }).ToList(),
                bags = TierGuideController.BagText.Keys.OrderBy(w => w).Select(BagBlock).ToList(),
                species = Enum.GetValues<CreatureType>().Where(TierGuideController.IsSandboxSpecies)
                    .Select(c => new { id = (int)c, name = GearEssences.SpeciesName(c) })
                    .OrderBy(c => c.name, StringComparer.OrdinalIgnoreCase).ToList(),
                // 0 or less = a rare takes no bag at all (ZoneRareExchange.BagRefusal)
                rare = new { maxUses = Math.Max(0L, ServerConfig.rare_bag_max_uses.Value), fee = ZoneRareExchange.BagFee },
                tiers,
            };
        }

        private static object BagBlock(uint wcid)
        {
            var w = DatabaseManager.World.GetCachedWeenie(wcid);
            return new
            {
                wcid,
                name = RoomAssignManager.ItemName(wcid),
                exists = w != null,
                icon = w?.GetProperty(PropertyDataId.Icon) ?? 0,
                underlay = w?.GetProperty(PropertyDataId.IconUnderlay) ?? 0,
                overlay = w?.GetProperty(PropertyDataId.IconOverlay) ?? 0,
                fx = w?.GetProperty(PropertyInt.UiEffects) ?? 0,
                vengeance = GearEssences.KindOf(wcid) == GearEssences.EssenceKind.Hunt,
            };
        }

        private static object TierBlock(int t, EvaluatedProfile p, Dictionary<string, StatCurve> stats, bool zcOn, Dictionary<uint, string> lastText)
        {
            var (drops, dropping) = DropBlock(t, zcOn);
            int? Cap(string stat) { var c = GearEssences.CapAt(p, stat, t); return c == int.MaxValue ? null : c; }

            var cards = new Dictionary<string, object>();
            foreach (var c in ZoneStatResolver.WeaponSpecials)
            {
                var (lo, hi) = ZoneStatResolver.WeaponResolveBand(c, t, stats, statsFetched: true);
                var chanceStat = GearEssences.CardChanceStat(c);
                var chance = chanceStat != null && p.WeaponCardEnabled(chanceStat) ? GearEssences.ChanceAt(p, chanceStat, t) : 0.0;
                cards[c.Key.ToString(CultureInfo.InvariantCulture)] = new { chance = N(chance), min = N(lo), max = N(hi) };
            }

            var lines = new Dictionary<string, object>();
            foreach (var d in ZoneModifiers.AllDefs.Where(d => d != null && d.Class != ZoneModifiers.ModifierClass.None && !d.SlotSpecial))
            {
                var (min, max) = ZoneStatResolver.EffectiveBand(d.Key, t);
                lines[d.Key.ToString(CultureInfo.InvariantCulture)] = new
                {
                    chance = N(GearEssences.ChanceAt(p, ZoneModifiers.LineChanceStat(d.Key), t)),
                    min = Math.Min(min, max), max = Math.Max(min, max),
                    slots = TierGuideController.SlotName(ZoneModifiers.EffectiveSlotMask(d, p.ModifierSlots)),
                };
            }

            var (lowThird, midThird, highThird) = ZoneModifiers.TierThirds(t);
            var traitSizes = WeaponTraits.SettingsFrom(p, t);
            var (up, down, topIndex) = GearEssences.TemperingSettings(p, t);
            var bands = WeaponScalingManager.SubGradeBands;
            var mad = GearEssences.MadnessSettingsFrom(p, t);
            var madScaled = GearEssences.MadnessScaled(mad);
            var madTotal = madScaled.Nothing + madScaled.OverMax + madScaled.Shift + madScaled.Remove;
            double Share(double part) => madTotal > 0 ? part / madTotal : 0.0;
            var (overLo, overHi) = GearEssences.MadnessOverMaxGrades(mad);

            return new
            {
                tier = t,
                weaponCap = Cap(ZoneStat.WeaponModifierCap),
                armorCap = Cap(ZoneStat.ArmorModifierCap),
                // a bag's new grade: low (0-333) / mid (334-666) / high (667-1000) thirds, in percent
                gradeOdds = new[] { lowThird, midThird, highThird },
                imbueChance = N(GearEssences.ChanceAt(p, ZoneStat.WeaponImbueChance, t)),
                cards,
                lines,
                jinxChance = N(GearEssences.BaneChance(p, t)),
                // the pick weight of each good trait in an adding bag's pool (beside the cards' own chances)
                traitWeights = WeaponTraits.All.Where(tr => !tr.IsBane)
                    .ToDictionary(tr => tr.Key.ToString(CultureInfo.InvariantCulture), tr => N(GearEssences.FillerWeight(p, tr, t))),
                traitSizes = new
                {
                    scholarXp = N(traitSizes.ScholarXp), fortunateBags = N(traitSizes.FortunateBags),
                    impoverishedXp = N(traitSizes.ImpoverishedXp), unluckyBags = N(traitSizes.UnluckyBags),
                    feebleDamage = N(traitSizes.FeebleDamage), vulnerableDamage = N(traitSizes.VulnerableDamage),
                },
                tempering = new { up = N(up), down = N(down), top = bands[Math.Clamp(topIndex, 0, bands.Length - 1)].Grade },
                madness = new
                {
                    nothing = N(Share(madScaled.Nothing)), overMax = N(Share(madScaled.OverMax)),
                    shift = N(Share(madScaled.Shift)), remove = N(Share(madScaled.Remove)),
                    overMaxLo = overLo, overMaxHi = overHi,              // grade points: an over-max property lands in lo..hi
                    shiftBy = GearEssences.GradePoints(mad.ShiftRange),  // grade points: a shift moves each property up to this
                },
                // CrushCritBonus.ForGrade reads no tier stats with Zone Control off (the built-in line)
                crushCritBonus = N(CrushCritBonus.CapFor(t, zcOn ? stats : null)),
                // the bags in the tier's drop tables (any rank; listed with Zone Control off too, when drops is empty); "what" (the bag's text with this tier's numbers)
                // only where it changed since the last tier that listed the bag - null = the same as there
                bags = dropping.Select(w =>
                {
                    var what = TierGuideController.BagText.TryGetValue(w, out var text) ? TierGuideController.FillBagText(text, p, t) : "";
                    var same = lastText.TryGetValue(w, out var before) && before == what;
                    lastText[w] = what;
                    return new { wcid = w, what = same ? null : what };
                }).ToList(),
                drops,
            };
        }

        /// <summary>How often a kill at the tier drops a bag and which one, per monster rank: the same reads GearEssences.TryRollDrop
        /// makes on the tier Default. Ranks with the same bags share one table; a rank that drops none is left out.</summary>
        private static (List<object> Tables, List<uint> Bags) DropBlock(int t, bool zcOn)
        {
            var tables = new List<(List<string> Ranks, int OneIn, string Key, List<(uint Wcid, double Share)> Bags)>();
            var dropping = new SortedSet<uint>();
            foreach (var rank in TierGuideController.RankOrder)
            {
                var rp = ZoneControlManager.EvaluateDefaultForDisplay(t, rank);
                var odds = rp == null ? 0 : ZoneStatResolver.OddsToInt(rp.Get(ZoneStat.BagOdds, 0.0));
                if (odds <= 0)
                    continue;
                var all = GearEssences.BagWeights(rp, true)
                    .Select(b => (b.Wcid, W: double.IsFinite(b.Weight) ? Math.Max(0.0, b.Weight) : 0.0))
                    .Where(b => b.W > 0).ToList();
                // a bag whose item is missing from the world database is never made: the rolls that pick it drop nothing
                var made = all.Where(b => DatabaseManager.World.GetCachedWeenie(b.Wcid) != null).ToList();
                var total = made.Sum(b => b.W);
                var oneInD = odds * all.Sum(b => b.W) / total;
                if (!(total > 0) || !double.IsFinite(total) || !double.IsFinite(oneInD))
                    continue;   // no weight, or weights so large their sum is not a number: no table anyone could use
                var oneIn = (int)Math.Clamp(Math.Round(oneInD), 1, int.MaxValue);
                foreach (var b in made)
                    dropping.Add(b.Wcid);
                if (!zcOn)
                    continue;   // no bag drops with Zone Control off: no odds, but the tier's bags still simulate (as the T11 guide's sandbox)
                var bags = made.Select(b => (b.Wcid, b.W / total)).ToList();
                var key = oneIn + "|" + string.Join(",", bags.Select(b => $"{b.Item1}:{b.Item2:R}"));
                var same = tables.FindIndex(x => x.Key == key);
                if (same >= 0) { tables[same].Ranks.Add(TierGuideController.RankLabel(rank)); continue; }
                tables.Add((new List<string> { TierGuideController.RankLabel(rank) }, oneIn, key, bags));
            }
            return (tables.Select(x => (object)new
            {
                ranks = x.Ranks,
                oneIn = x.OneIn,
                bags = x.Bags.Select(b => new { wcid = b.Wcid, share = N(b.Share) }).ToList(),
            }).ToList(), dropping.ToList());
        }

        // ---- the wire -----------------------------------------------------------------------------------------------------

        /// <summary>Characters per chat line. 600 is what the storage plugin's channel uses on retail (TEST 12-12).</summary>
        internal const int Chunk = 600;

        /// <summary>The catalogue as plugin chat lines: "[[BC+]]version|i/n|part", i from 1. Pure.</summary>
        internal static List<string> Lines(string json, string version)
        {
            json ??= "";
            var n = Math.Max(1, (json.Length + Chunk - 1) / Chunk);
            var lines = new List<string>(n);
            for (var i = 0; i < n; i++)
            {
                var start = i * Chunk;
                var part = start < json.Length ? json.Substring(start, Math.Min(Chunk, json.Length - start)) : "";
                lines.Add($"[[BC+]]{version}|{i + 1}/{n}|{part}");
            }
            return lines;
        }
    }
}
