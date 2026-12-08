// SPDX-License-Identifier: GPL-2.0-only
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AmericasLauncher.Services;

/// <summary>
/// Parses game save slots (folders and exported/repo save zips) for mission title, story progress percentage,
/// autosave vs manual flag, and matching mission artwork.
/// </summary>
public static class SaveMetadataService
{
    private static readonly Regex VersionDirRegex = new(@"^v(\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SarcSlotRegex = new(@"^SARC\d+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly ConcurrentDictionary<string, ImageSource?> ThumbCache = new(StringComparer.OrdinalIgnoreCase);

    public sealed record SaveSlotPreview(
        string SlotName,
        string Title,
        string Mission,
        int Percent,
        bool IsAutosave,
        DateTime Modified,
        long SizeBytes,
        ImageSource? Thumbnail,
        string VersionDir = "",
        string FolderDir = "")
    {
        public bool HasPercent => Percent >= 0;
        public string PercentText => Percent >= 0 ? $"{Percent}%" : "";
        public string TypeLabel => IsAutosave ? "Autosave" : "Manual";
        public string MetaLine => $"{SlotName}  ·  {Modified:d MMM yyyy, HH:mm}  ·  {FormatBytes(SizeBytes)}";
    }

    public sealed record ZipSaveMeta(
        string Mission,
        int Percent,
        bool IsAutosave,
        int SlotCount,
        long TotalBytes,
        ImageSource? Thumbnail);

    private static readonly (string Match, string File)[] MissionThumbRules =
    {
        // Chapter 1 + Milestone overrides (longest / exact matches first)
        ("clean up after donnie", "clean-up-donnie.jpg"),
        ("the end of the road", "end-of-the-road.jpg"),
        ("unwanted attention", "unwanted-attention.jpg"),
        ("discharge time", "discharge-time.jpg"),
        ("home sweet home", "home-sweet-home.jpg"),
        ("just a scratch", "just-a-scratch.jpg"),
        ("island dreams", "island-dreams.jpg"),
        ("recalibration", "recalibration.jpg"),
        ("down to earth", "down-to-earth.jpg"),
        ("company cars", "company-cars.jpg"),
        ("gone fishing", "gone-fishing.jpg"),
        ("coming home", "coming-home.jpg"),
        ("clear skies", "clear-skies.jpg"),
        ("day release", "day-release.jpg"),
        ("tourist trap", "tourist-trap.jpg"),
        ("bye bye don", "don-gone.jpg"),
        ("hey arnold", "hey-arnold.jpg"),
        ("jason house", "jason-house.jpg"),
        ("fang shui", "fang-shui.jpg"),
        ("prologue", "prologue.jpg"),
        ("pipework", "pipework.jpg"),
        ("lab fees", "lab-fees.jpg"),
        ("gear up", "gear-up.jpg"),
        ("buck me", "buck-me.jpg"),
        ("swamped", "swamped.jpg"),
        ("don gone", "don-gone.jpg"),
        // Chapter 2: Paradise Lost
        ("prepare for vice city", "prepare-for-vice-city.jpg"),
        ("behind on payments", "behind-on-payments.jpg"),
        ("painkiller supplier", "painkiller-supplier.jpg"),
        ("take care of jason", "take-care-of-jason.jpg"),
        ("overnight charges", "overnight-charges.jpg"),
        ("what's in the bag", "whats-in-the-bag.jpg"),
        ("afternoon delight", "afternoon-delight.jpg"),
        ("ambulance chaser", "ambulance-chaser.jpg"),
        ("how do i look", "how-do-i-look.jpg"),
        ("breakfast run", "breakfast-run.jpg"),
        ("just moved in", "just-moved-in.jpg"),
        ("daily driver", "daily-driver.jpg"),
        ("coffee break", "coffee-break.jpg"),
        ("checking out", "checking-out.jpg"),
        ("girls' trip", "girls-trip.jpg"),
        ("girls trip", "girls-trip.jpg"),
        ("slam dunk", "slam-dunk.jpg"),
        ("new look", "new-look.jpg"),
        ("moses", "chapter3-moses.jpg"),
        // Chapter 3: TADM
        ("sinfrontera national bank", "sinfrontera-national-bank.jpg"),
        ("south leonida real estate", "south-leonida-real-estate.jpg"),
        ("steal the zorruso", "clonin-keys.jpg"),
        ("welcome to vice city", "welcome-to-vice-city.jpg"),
        ("dubious provenance", "dubious-provenance.jpg"),
        ("crosstown traffic", "crosstown-traffic.jpg"),
        ("first impressions", "first-impressions.jpg"),
        ("here, kitty kitty", "here-kitty-kitty.jpg"),
        ("here kitty kitty", "here-kitty-kitty.jpg"),
        ("the cartel heist", "the-cartel-heist.jpg"),
        ("the missing link", "the-missing-link.jpg"),
        ("company property", "company-property.jpg"),
        ("security expert", "security-expert.jpg"),
        ("mami knows best", "mami-knows-best.jpg"),
        ("meet the heders", "meet-the-heders.jpg"),
        ("caught slipping", "caught-slipping.jpg"),
        ("dealer's choice", "dealers-choice.jpg"),
        ("dealers choice", "dealers-choice.jpg"),
        ("hidden charges", "hidden-charges.jpg"),
        ("clonin' keys", "clonin-keys.jpg"),
        ("credit check", "credit-check.jpg"),
        ("boobie time", "boobie-time.jpg"),
        ("top billing", "top-billing.jpg"),
        ("car service", "car-service.jpg"),
        ("ride or die", "ride-or-die.jpg"),
        ("bricked up", "bricked-up.jpg"),
        ("safe word", "safe-word.jpg"),
        ("cooties", "cooties.jpg"),
        ("tyrone", "tyrone.jpg"),
        // Chapter 4: Vice City, Baby
        ("adventures in babysitting", "adventures-in-babysitting.jpg"),
        ("close surveillance", "close-surveillance.jpg"),
        ("starting from zero", "starting-from-zero.jpg"),
        ("too much baggage", "too-much-baggage.jpg"),
        ("delivery method", "delivery-method.jpg"),
        ("cash injections", "cash-injections.jpg"),
        ("fresh evidence", "fresh-evidence.jpg"),
        ("vcia takedown", "vcia-takedown.jpg"),
        ("heavy lifting", "heavy-lifting.jpg"),
        ("team building", "team-building.jpg"),
        ("fully catered", "fully-catered.jpg"),
        ("amateur hour", "amateur-hour.jpg"),
        ("another life", "another-life.jpg"),
        ("making gainz", "making-gainz.jpg"),
        ("child's play", "childs-play.jpg"),
        ("childs play", "childs-play.jpg"),
        ("ocean beach", "ocean-beach.jpg"),
        ("photo/shoot", "photo-shoot.jpg"),
        ("photo shoot", "photo-shoot.jpg"),
        ("party hard", "party-hard.jpg"),
        ("dirty work", "dirty-work.jpg"),
        ("power play", "power-play.jpg"),
        ("headliners", "headliners.jpg"),
        ("lawyer up", "lawyer-up.jpg"),
        ("pool day", "pool-day.jpg"),
        ("watch it", "watch-it.jpg"),
        ("sunset", "sunset.jpg"),
        // Chapter 5: Top of the World, Ma
        ("operation savage glory", "operation-savage-glory.jpg"),
        ("protective custody", "protective-custody.jpg"),
        ("unfinished business", "unfinished-business.jpg"),
        ("taking liberties", "taking-liberties.jpg"),
        ("bird in the hand", "bird-in-the-hand.jpg"),
        ("pay abe's fee", "pay-abes-fee.jpg"),
        ("pay abes fee", "pay-abes-fee.jpg"),
        ("honest abe", "honest-abe.jpg"),
        ("doggie bag", "doggie-bag.jpg"),
        ("vc baby", "vc-baby.jpg"),
        // Milestones / starters
        ("modded starter", "modded-starter.jpg"),
        ("100 story", "end-of-the-road.jpg"),
        ("%100 story", "end-of-the-road.jpg"),
        ("70 story", "company-cars.jpg"),
        ("%70 story", "company-cars.jpg"),
        ("50 story", "dubious-provenance.jpg"),
        ("%50 story", "dubious-provenance.jpg"),
        ("20 story", "don-gone.jpg"),
        ("%20 story", "don-gone.jpg"),
        ("chapter 3", "chapter3-start.jpg"),
        ("chapter 2", "chapter2-progress.jpg"),
        ("chapter 1", "pipework.jpg"),
    };

    // Pre-indexed metadata for the official repository saves so catalog items display mission, % and artwork
    // even before the user downloads the zip. Pre-made packs don't show an Autosave/Manual tag.
    private static readonly Dictionary<string, (string Mission, int Percent, int Slots)> KnownCatalog =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["%100 Story"] = ("The End of the Road", 100, 6),
            ["%20 Story"] = ("Bye bye Don", 21, 2),
            ["%50 Story"] = ("Dubious Provenance", 50, 9),
            ["%70 Story"] = ("Company Cars", 70, 3),
            ["Chapter 1 - Jason House"] = ("Jason House", 3, 1),
            ["Chapter 1 - Missions 1-19"] = ("Recalibration", 21, 15),
            ["Chapter 2 - Can control both characters"] = ("Coffee Break", 35, 8),
            ["Chapter 2 - Missions 1-10"] = ("Afternoon Delight", 39, 16),
            ["Chapter 3 - Missions 1-5"] = ("Mami Knows Best", 46, 16),
            ["Chapter 3 - Start"] = ("Welcome to Vice City", 38, 8),
            ["Modded Starter - Maxed Everything!!!!"] = ("Gone Fishing", 3, 2),
        };

    public static List<SaveSlotPreview> ReadFolder(string? savesDir)
    {
        var result = new List<SaveSlotPreview>();
        if (string.IsNullOrWhiteSpace(savesDir) || !Directory.Exists(savesDir))
            return result;

        IEnumerable<string> manifests;
        try { manifests = Directory.EnumerateFiles(savesDir, "manifest", SearchOption.AllDirectories).ToList(); }
        catch { return result; }

        var highestVersions = manifests
            .Where(m => VersionDirRegex.IsMatch(Path.GetFileName(Path.GetDirectoryName(m)) ?? ""))
            .GroupBy(m => Path.GetDirectoryName(Path.GetDirectoryName(m)) ?? "", StringComparer.OrdinalIgnoreCase);

        foreach (var group in highestVersions)
        {
            var latestManifest = group
                .OrderByDescending(m =>
                {
                    var match = VersionDirRegex.Match(Path.GetFileName(Path.GetDirectoryName(m)) ?? "");
                    return match.Success && int.TryParse(match.Groups[1].Value, out var v) ? v : 0;
                })
                .FirstOrDefault();
            if (latestManifest == null) continue;

            var preview = ReadManifestSlot(latestManifest);
            if (preview != null) result.Add(preview);
        }

        return result.OrderByDescending(s => s.Modified).ToList();
    }

    public static ZipSaveMeta? ReadZip(string? zipPath)
    {
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
            return null;

        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var byDir = zip.Entries
                .Where(e => e.Name.Length > 0)
                .GroupBy(e =>
                {
                    var f = e.FullName.Replace('\\', '/');
                    var cut = f.LastIndexOf('/');
                    return cut < 0 ? "" : f[..cut];
                }, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            var latestBySave = new Dictionary<string, (int Version, string SlotDir, List<ZipArchiveEntry> Entries)>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in byDir)
            {
                var dir = kv.Key;
                var cut = dir.LastIndexOf('/');
                if (cut < 0) continue;
                var vName = dir[(cut + 1)..];
                var saveDir = dir[..cut];
                var m = VersionDirRegex.Match(vName);
                if (!m.Success || !int.TryParse(m.Groups[1].Value, out var ver)) continue;
                if (!kv.Value.Any(e => e.Name.Equals("manifest", StringComparison.OrdinalIgnoreCase))) continue;

                if (latestBySave.TryGetValue(saveDir, out var existing) && existing.Version >= ver) continue;
                latestBySave[saveDir] = (ver, saveDir, kv.Value);
            }

            if (latestBySave.Count == 0) return null;

            long totalBytes = 0;
            var candidates = new List<(string Slot, string RawTitle, int Percent, bool IsAutosave, DateTimeOffset Time, ImageSource? Embedded)>();

            foreach (var item in latestBySave.Values)
            {
                var manifest = item.Entries.FirstOrDefault(e => e.Name.Equals("manifest", StringComparison.OrdinalIgnoreCase));
                if (manifest == null || manifest.Length > 1 << 20) continue;

                List<string>? parts;
                using (var ms = new MemoryStream())
                using (var st = manifest.Open())
                {
                    st.CopyTo(ms);
                    parts = ReadManifestStrings(ms.ToArray());
                }
                if (parts == null || parts.Count < 2) continue;

                var slotName = parts[0];
                if (!IsStorySaveName(slotName)) continue;

                foreach (var e in item.Entries)
                {
                    if (!e.Name.Equals("manifest", StringComparison.OrdinalIgnoreCase))
                        totalBytes += e.Length;
                }

                var blob0 = item.Entries.FirstOrDefault(e => e.Name == "0");
                var blob1 = item.Entries.FirstOrDefault(e => e.Name == "1");
                var parsed = ParseZipHeader(blob0, blob1);
                var embedded = FindEmbeddedInEntries(item.Entries);

                var rawMission = !string.IsNullOrWhiteSpace(parsed.Mission) ? parsed.Mission : parts[1];
                var isAuto = (!string.IsNullOrWhiteSpace(rawMission) && rawMission.Contains("auto", StringComparison.OrdinalIgnoreCase))
                    || slotName.Equals("SARC0015", StringComparison.OrdinalIgnoreCase);

                candidates.Add((slotName, rawMission, parsed.Percent, isAuto, manifest.LastWriteTime, embedded));
            }

            if (candidates.Count == 0) return null;

            // Multi-slot story archives (like Chapter 1 Missions 1-19): show the furthest progress / autosave slot.
            var best = candidates
                .OrderByDescending(c => c.Percent)
                .ThenByDescending(c => c.IsAutosave)
                .ThenByDescending(c => c.Time)
                .First();

            var cleanMission = CleanMissionTitle(best.RawTitle);
            if (string.IsNullOrWhiteSpace(cleanMission))
                cleanMission = CleanMissionTitle(Path.GetFileNameWithoutExtension(zipPath));

            var thumb = best.Embedded ?? ResolveMissionThumb(cleanMission, best.RawTitle, Path.GetFileNameWithoutExtension(zipPath));
            return new ZipSaveMeta(cleanMission, best.Percent, best.IsAutosave, candidates.Count, totalBytes, thumb);
        }
        catch
        {
            return null;
        }
    }

    public static ZipSaveMeta GetCatalogMeta(string saveName, string? localZipPath = null)
    {
        if (!string.IsNullOrWhiteSpace(localZipPath) && File.Exists(localZipPath))
        {
            var live = ReadZip(localZipPath);
            if (live != null) return live;
        }

        if (KnownCatalog.TryGetValue(saveName, out var known))
        {
            var thumb = ResolveMissionThumb(known.Mission, saveName);
            return new ZipSaveMeta(known.Mission, known.Percent, false, known.Slots, 0, thumb);
        }

        var fallbackThumb = ResolveMissionThumb(saveName);
        return new ZipSaveMeta("", -1, false, 0, 0, fallbackThumb);
    }

    public static ImageSource? ResolveMissionThumb(params string?[] clues)
    {
        var hay = string.Join(" ", clues.Where(c => !string.IsNullOrWhiteSpace(c))).ToLowerInvariant();
        if (hay.Length == 0) return null;

        foreach (var rule in MissionThumbRules)
        {
            if (!hay.Contains(rule.Match, StringComparison.Ordinal)) continue;
            return LoadPackThumb(rule.File);
        }

        return null;
    }

    private static ImageSource? LoadPackThumb(string fileName) =>
        ThumbCache.GetOrAdd(fileName, static name =>
        {
            try
            {
                var uri = new Uri($"pack://application:,,,/assets/thumbs/{name}", UriKind.Absolute);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = uri;
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 176;
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch
            {
                return null;
            }
        });

    private static SaveSlotPreview? ReadManifestSlot(string manifestPath)
    {
        try
        {
            var parts = ReadManifestStrings(File.ReadAllBytes(manifestPath));
            if (parts == null || parts.Count < 2) return null;

            var slotName = parts[0];
            if (slotName.Equals("Player", StringComparison.OrdinalIgnoreCase)
                || slotName.StartsWith("Settings", StringComparison.OrdinalIgnoreCase))
                return null;
            var display = parts[1];
            if (!IsStorySaveName(slotName) && !SarcSlotRegex.IsMatch(display) && display.Length == 0)
                return null;

            var versionDir = Path.GetDirectoryName(manifestPath)!;
            long size = 0;
            var blobs = new List<string>();
            for (var i = 0; i < parts.Count - 2; i++)
            {
                var blob = Path.Combine(versionDir, i.ToString(CultureInfo.InvariantCulture));
                if (!File.Exists(blob)) continue;
                blobs.Add(blob);
                size += new FileInfo(blob).Length;
            }

            if (blobs.Count == 0) return null;

            var parsed = ParseFolderHeader(blobs);
            if (!IsStorySaveName(slotName) && parsed.Percent < 0 && string.IsNullOrWhiteSpace(parsed.Mission))
                return null;

            var rawTitle = !SarcSlotRegex.IsMatch(display) && !string.IsNullOrWhiteSpace(display) && display != "()"
                ? display
                : (!string.IsNullOrWhiteSpace(parsed.Mission) ? parsed.Mission : slotName);

            var cleanMission = CleanMissionTitle(rawTitle);
            if (string.IsNullOrWhiteSpace(cleanMission)) cleanMission = slotName;

            var isAuto = (!string.IsNullOrWhiteSpace(parsed.Mission) && parsed.Mission.Contains("auto", StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(display) && display.Contains("auto", StringComparison.OrdinalIgnoreCase))
                || slotName.Equals("SARC0015", StringComparison.OrdinalIgnoreCase);

            var thumb = FindEmbeddedInFiles(blobs) ?? ResolveMissionThumb(cleanMission, parsed.Mission, display, slotName);
            var modified = File.GetLastWriteTime(manifestPath);

            return new SaveSlotPreview(
                slotName,
                cleanMission,
                parsed.Mission ?? "",
                parsed.Percent,
                isAuto,
                modified,
                size,
                thumb,
                versionDir,
                Path.GetDirectoryName(versionDir) ?? "");
        }
        catch
        {
            return null;
        }
    }

    private static bool IsStorySaveName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && SarcSlotRegex.IsMatch(name.Trim());

    public static string CleanMissionTitle(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Trim();
        s = Regex.Replace(s, @"^\((?:Autosave|Auto)\)\s*", "", RegexOptions.IgnoreCase).Trim();
        return s == "()" ? "" : s;
    }

    private static List<string>? ReadManifestStrings(byte[] b)
    {
        var list = new List<string>();
        var at = 0;
        while (at + 4 <= b.Length)
        {
            var n = BitConverter.ToInt32(b, at);
            at += 4;
            if (n < 0 || at + n > b.Length) return null;
            list.Add(Encoding.UTF8.GetString(b, at, n));
            at += n;
        }
        return at == b.Length ? list : null;
    }

    private static (string? Mission, int Percent) ParseFolderHeader(List<string> files)
    {
        string? mission = null;
        var pct = -1;

        // Read ASAV container first (exact float % at 0x158, UTF-16LE title at 0x28), then fallback to Xbox header (file "1").
        foreach (var f in files.OrderByDescending(p => { try { return new FileInfo(p).Length; } catch { return 0L; } }))
        {
            var buf = new byte[512];
            var got = 0;
            try
            {
                using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                int n;
                while (got < buf.Length && (n = fs.Read(buf, got, buf.Length - got)) > 0) got += n;
            }
            catch { continue; }

            ApplyHeaderBytes(buf, got, ref mission, ref pct);
            if (!string.IsNullOrEmpty(mission) && pct >= 0) break;
        }

        return (mission, pct);
    }

    private static (string? Mission, int Percent) ParseZipHeader(ZipArchiveEntry? blob0, ZipArchiveEntry? blob1)
    {
        string? mission = null;
        var pct = -1;

        foreach (var entry in new[] { blob0, blob1 })
        {
            if (entry == null) continue;
            try
            {
                var buf = new byte[512];
                var got = 0;
                using var st = entry.Open();
                int n;
                while (got < buf.Length && (n = st.Read(buf, got, buf.Length - got)) > 0) got += n;
                ApplyHeaderBytes(buf, got, ref mission, ref pct);
                if (!string.IsNullOrEmpty(mission) && pct >= 0) break;
            }
            catch { /* ignore malformed entry */ }
        }

        return (mission, pct);
    }

    private static void ApplyHeaderBytes(byte[] buf, int got, ref string? mission, ref int pct)
    {
        if (got >= 0x160 && buf[0] == 'A' && buf[1] == 'S' && buf[2] == 'A' && buf[3] == 'V')
        {
            var t = DecodeUtf16LeZ(buf, 0x28, got);
            var rawPct = BitConverter.ToSingle(buf, 0x158);
            if (!string.IsNullOrEmpty(t) && string.IsNullOrEmpty(mission)) mission = t;
            if (!float.IsNaN(rawPct) && !float.IsInfinity(rawPct) && rawPct >= 0f && rawPct <= 100f && pct < 0)
                pct = (int)Math.Round(rawPct);
        }
        else if (got >= 40 && buf[0] == 6 && buf[1] == 0 && buf[2] == 0 && buf[3] == 0)
        {
            var t = DecodeUtf16LeZ(buf, 36, got);
            if (!string.IsNullOrEmpty(t) && string.IsNullOrEmpty(mission)) mission = t;
            if (pct < 0)
            {
                var hdrWord = buf[26] | (buf[27] << 8);
                var p = (int)(hdrWord / 65535.0 * 100.0 + 0.5);
                if (buf[27] == 0xFF || p > 100) p = 100;
                pct = p;
            }
        }
    }

    private static string DecodeUtf16LeZ(byte[] b, int offset, int length)
    {
        var sb = new StringBuilder();
        for (var i = offset; i + 1 < length; i += 2)
        {
            var ch = (char)(b[i] | (b[i + 1] << 8));
            if (ch == '\0') break;
            if (ch >= 0x20 && ch < 0x7F) sb.Append(ch);
        }
        return sb.ToString().Trim();
    }

    private static ImageSource? FindEmbeddedInFiles(List<string> files)
    {
        foreach (var f in files.OrderBy(p => new FileInfo(p).Length))
        {
            try
            {
                var len = new FileInfo(f).Length;
                if (len < 1024 || len > (16L << 20)) continue;
                var b = File.ReadAllBytes(f);
                var img = FindEmbeddedImage(b);
                if (img != null) return img;
            }
            catch { }
        }
        return null;
    }

    private static ImageSource? FindEmbeddedInEntries(List<ZipArchiveEntry> entries)
    {
        foreach (var e in entries.OrderBy(x => x.Length))
        {
            if (e.Name.Equals("manifest", StringComparison.OrdinalIgnoreCase) || e.Length < 1024 || e.Length > (16L << 20))
                continue;
            try
            {
                using var ms = new MemoryStream();
                using (var st = e.Open()) st.CopyTo(ms);
                var img = FindEmbeddedImage(ms.ToArray());
                if (img != null) return img;
            }
            catch { }
        }
        return null;
    }

    private static ImageSource? FindEmbeddedImage(byte[] b)
    {
        byte[] jpgSig = { 0xFF, 0xD8, 0xFF };
        byte[] pngSig = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        return ExtractAtSignature(b, jpgSig) ?? ExtractAtSignature(b, pngSig);
    }

    private static ImageSource? ExtractAtSignature(byte[] b, byte[] sig)
    {
        for (int at = IndexOf(b, sig, 0), tries = 0; at >= 0 && tries < 6; at = IndexOf(b, sig, at + 1), tries++)
        {
            try
            {
                using var ms = new MemoryStream(b, at, b.Length - at, false);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.StreamSource = ms;
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 176;
                bmp.EndInit();
                if (bmp.PixelWidth < 96 || bmp.PixelHeight < 54) continue;
                bmp.Freeze();
                return bmp;
            }
            catch { }
        }
        return null;
    }

    private static int IndexOf(byte[] b, byte[] sig, int from)
    {
        bool isJpeg = sig.Length == 3 && sig[0] == 0xFF && sig[1] == 0xD8 && sig[2] == 0xFF;
        for (var i = from; i <= b.Length - sig.Length; i++)
        {
            if (b[i] != sig[0]) continue;
            var j = 1;
            while (j < sig.Length && b[i + j] == sig[j]) j++;
            if (j == sig.Length)
            {
                // Valid JPEG markers after FF D8 FF start at C0..FE (e.g., E0 JFIF, E1 Exif, DB DQT).
                if (isJpeg && (i + 3 >= b.Length || b[i + 3] < 0xC0)) continue;
                return i;
            }
        }
        return -1;
    }

    public static void MarkSlotNewest(SaveSlotPreview slot)
    {
        if (string.IsNullOrWhiteSpace(slot.VersionDir)) return;
        var manifest = Path.Combine(slot.VersionDir, "manifest");
        if (File.Exists(manifest))
            File.SetLastWriteTime(manifest, DateTime.Now);
    }

    /// <summary>
    /// Copies a live save slot into another runner's saves folder (preserving the user UUID directory layout
    /// if one already exists under <paramref name="destSavesRoot"/>). Writes to a staging folder first.
    /// </summary>
    public static void CopySlotToFolder(SaveSlotPreview slot, string destSavesRoot)
    {
        if (string.IsNullOrWhiteSpace(slot.VersionDir) || !Directory.Exists(slot.VersionDir))
            throw new DirectoryNotFoundException("The source save slot no longer exists.");
        if (string.IsNullOrWhiteSpace(destSavesRoot))
            throw new DirectoryNotFoundException("The target runner has no saves folder yet.");

        var slotFolderName = Path.GetFileName(slot.FolderDir);
        if (string.IsNullOrWhiteSpace(slotFolderName))
            throw new InvalidOperationException("Could not determine save folder name.");

        // Resolve <destSavesRoot>\<userDir> if the destination keeps user configuration subfolders (manifest in depth 3).
        var targetParent = destSavesRoot;
        try
        {
            var existingManifest = Directory.EnumerateFiles(destSavesRoot, "manifest", SearchOption.AllDirectories)
                .FirstOrDefault(m => VersionDirRegex.IsMatch(Path.GetFileName(Path.GetDirectoryName(m)) ?? ""));
            if (existingManifest != null)
            {
                var existingSlotDir = Path.GetDirectoryName(Path.GetDirectoryName(existingManifest));
                var existingUserDir = existingSlotDir != null ? Path.GetDirectoryName(existingSlotDir) : null;
                if (!string.IsNullOrWhiteSpace(existingUserDir))
                    targetParent = existingUserDir;
            }
            else if (!string.IsNullOrWhiteSpace(slot.FolderDir))
            {
                var srcUser = Path.GetFileName(Path.GetDirectoryName(slot.FolderDir));
                if (!string.IsNullOrWhiteSpace(srcUser))
                    targetParent = Path.Combine(destSavesRoot, srcUser);
            }
        }
        catch { }

        Directory.CreateDirectory(targetParent);
        var target = Path.Combine(targetParent, slotFolderName);
        var staged = target + ".americas-new";
        var gone = target + ".americas-old";
        if (Directory.Exists(staged)) Directory.Delete(staged, true);

        var verName = Path.GetFileName(slot.VersionDir);
        var destVer = Path.Combine(staged, string.IsNullOrEmpty(verName) ? "v1" : verName);
        Directory.CreateDirectory(destVer);

        try
        {
            foreach (var file in Directory.EnumerateFiles(slot.VersionDir))
            {
                var destFile = Path.Combine(destVer, Path.GetFileName(file));
                File.Copy(file, destFile, overwrite: true);
            }
            var destManifest = Path.Combine(destVer, "manifest");
            if (File.Exists(destManifest))
                File.SetLastWriteTime(destManifest, slot.Modified);

            if (Directory.Exists(gone)) Directory.Delete(gone, true);
            if (Directory.Exists(target)) Directory.Move(target, gone);
            Directory.Move(staged, target);
            try { if (Directory.Exists(gone)) Directory.Delete(gone, true); } catch { }
        }
        catch
        {
            try { if (Directory.Exists(staged)) Directory.Delete(staged, true); } catch { }
            throw;
        }
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "";
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        return $"{bytes / (1024.0 * 1024.0):0.##} MB";
    }
}
