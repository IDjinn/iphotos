using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace iPhotos.Application.Services;

/// <summary>
/// Google Takeout metadata for zip import entries. Takeout strips EXIF from some
/// media, so the sidecar JSON files (<c>&lt;media&gt;.json</c> legacy layout,
/// <c>&lt;media&gt;.supplemental-metadata.json</c> current layout) and the
/// <c>YYYY-MM-DD</c> date folders are the only reliable metadata source.
/// </summary>
public static class TakeoutMetadata
{
    /// <summary>Current-layout sidecar marker (<c>&lt;media&gt;.supplemental-metadata.json</c>),
    /// often truncated by Takeout's file-name cap.</summary>
    private const string SupplementalMarker = "supplemental-metadata";
    private const string JsonSuffix = ".json";

    /// <summary>Full-date folder segments only: a year-only folder ("Fotos de 2025")
    /// pins nothing — a wrong-but-present date would block the better EXIF date from
    /// filling in later.</summary>
    private static readonly Regex FolderDatePattern =
        new(@"(?<!\d)(?<year>20\d{2})-(?<month>\d{2})-(?<day>\d{2})(?!\d)", RegexOptions.Compiled);

    /// <summary>
    /// Indexes sidecar entries per directory, decoding the Takeout naming quirks
    /// (see <see cref="SidecarIndex"/>).
    /// </summary>
    public static SidecarIndex BuildSidecarIndex(IEnumerable<ZipArchiveEntry> entries)
    {
        var index = new SidecarIndex();
        foreach (var entry in entries)
        {
            index.Add(entry);
        }

        return index;
    }

    /// <summary>
    /// Resolves the import seed for a media entry: the sidecar JSON describing it (same
    /// directory, any Takeout naming variant), with the date folder filling only a
    /// missing takenAt.
    /// </summary>
    public static PhotoImportSeed ResolveSeed(string entryFullName, SidecarIndex sidecarIndex)
    {
        var normalized = entryFullName.Replace('\\', '/');
        var sidecar = sidecarIndex.Find(normalized);
        if (sidecar is null)
        {
            return new PhotoImportSeed(FolderDate(normalized), null, null, null, null);
        }

        var parsed = ParseSidecar(sidecar);
        return parsed with
        {
            TakenAt = parsed.TakenAt ?? FolderDate(normalized),
            FromSidecar = true,
            TakenAtFromSidecar = parsed.TakenAt is not null,
        };
    }

    /// <summary>
    /// Sidecar lookup tolerant of the ways Google Takeout names sidecars:
    /// <list type="bullet">
    ///   <item>Both layouts: <c>a.jpg.json</c> (legacy) and <c>a.jpg.supplemental-metadata.json</c>.</item>
    ///   <item>Truncation: file names are capped (~51 chars), so the suffix becomes
    ///   <c>.supplemental-metad.json</c>, <c>.suppl.json</c>, <c>.s.json</c>… and very long
    ///   media names lose their tail (<c>Screenshot_…_com.insta.json</c>).</item>
    ///   <item>Numbered duplicates: <c>a(1).jpg</c> is described by <c>a.jpg(1).json</c> or
    ///   <c>a.jpg.supplemental-metadata(1).json</c> — the counter moves to the end.</item>
    ///   <item>Extension-less sidecars: <c>IMG_1.json</c> for <c>IMG_1.jpg</c>/<c>IMG_1.mp4</c>.</item>
    ///   <item>Edited copies: <c>a-edited.jpg</c> (localized: <c>-editado</c>, <c>-bearbeitet</c>…)
    ///   has no sidecar of its own and borrows the original's.</item>
    /// </list>
    /// Matching is case-insensitive, Unicode-normalized (NFC) and never crosses directories.
    /// </summary>
    public sealed class SidecarIndex
    {
        /// <summary>Truncated sidecar names are matched by prefix only when long enough to
        /// have plausibly hit the name cap — short names prefix-matching other files
        /// ("IMG_12.json" vs "IMG_123.jpg") would be false positives.</summary>
        private const int MinTruncatedNameLength = 40;

        private static readonly Regex CounterPattern = new(@"\((?<n>\d+)\)$", RegexOptions.Compiled);

        /// <summary>Google localizes the edited-copy suffix by account language.</summary>
        private static readonly string[] EditedSuffixes =
        [
            "-edited", "-editado", "-editada", "-bearbeitet", "-bewerkt", "-modifié", "-modifie",
            "-modificato", "-edytowane", "-redigeret", "-redigerad", "-muokattu", "-upraveno",
            "-編集済み", "-편집됨", "-已编辑", "-已編輯", "-изменено",
        ];

        private readonly Dictionary<string, List<Sidecar>> _byDirectory = new(StringComparer.OrdinalIgnoreCase);

        private sealed record Sidecar(string Base, int Counter, bool PossiblyTruncated, ZipArchiveEntry Entry);

        internal void Add(ZipArchiveEntry entry)
        {
            var fullName = Normalize(entry.FullName);
            if (!fullName.EndsWith(JsonSuffix, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var (directory, fileName) = Split(fullName);
            var name = fileName[..^JsonSuffix.Length];

            // The duplicate counter is always the last thing before ".json".
            var counter = 0;
            var counterMatch = CounterPattern.Match(name);
            if (counterMatch.Success)
            {
                counter = int.Parse(counterMatch.Groups["n"].Value, CultureInfo.InvariantCulture);
                name = name[..counterMatch.Index];
            }

            // Drop the (possibly truncated) ".supplemental-metadata" marker.
            var lastDot = name.LastIndexOf('.');
            if (lastDot > 0)
            {
                var tail = name[(lastDot + 1)..];
                if (tail.Length > 0 && SupplementalMarker.StartsWith(tail, StringComparison.OrdinalIgnoreCase))
                {
                    name = name[..lastDot];
                }
            }

            if (name.Length == 0)
            {
                return;
            }

            // Length check on the on-disk name without the counter, which Google appends
            // after truncating.
            var possiblyTruncated = fileName.Length - (counterMatch.Success ? counterMatch.Length : 0)
                >= MinTruncatedNameLength;

            if (!_byDirectory.TryGetValue(directory, out var list))
            {
                list = [];
                _byDirectory[directory] = list;
            }

            list.Add(new Sidecar(name, counter, possiblyTruncated, entry));
        }

        /// <summary>Finds the sidecar describing a media entry, or null.</summary>
        public ZipArchiveEntry? Find(string mediaFullName)
        {
            var (directory, fileName) = Split(Normalize(mediaFullName));
            if (!_byDirectory.TryGetValue(directory, out var sidecars))
            {
                return null;
            }

            // Exact names win, so a media file that happens to look numbered or edited
            // still pairs with a sidecar written for its literal name.
            return Match(sidecars, fileName, 0)
                ?? (TrySplitCounter(fileName, out var original, out var counter)
                    ? Match(sidecars, original, counter)
                    : null)
                ?? (TryStripEdited(fileName, out var unedited)
                    ? Match(sidecars, unedited, 0)
                    : null);
        }

        private static ZipArchiveEntry? Match(List<Sidecar> sidecars, string mediaName, int counter)
        {
            var stem = Path.GetFileNameWithoutExtension(mediaName);
            Sidecar? stemMatch = null;
            Sidecar? prefixMatch = null;

            foreach (var sidecar in sidecars)
            {
                if (sidecar.Counter != counter)
                {
                    continue;
                }

                if (sidecar.Base.Equals(mediaName, StringComparison.OrdinalIgnoreCase))
                {
                    return sidecar.Entry;
                }

                if (stem.Length > 0 && sidecar.Base.Equals(stem, StringComparison.OrdinalIgnoreCase))
                {
                    stemMatch ??= sidecar;
                }
                else if (sidecar.PossiblyTruncated
                    && mediaName.StartsWith(sidecar.Base, StringComparison.OrdinalIgnoreCase)
                    && (prefixMatch is null || sidecar.Base.Length > prefixMatch.Base.Length))
                {
                    prefixMatch = sidecar;
                }
            }

            return (stemMatch ?? prefixMatch)?.Entry;
        }

        /// <summary><c>a(1).jpg</c> → (<c>a.jpg</c>, 1).</summary>
        private static bool TrySplitCounter(string fileName, out string original, out int counter)
        {
            var extension = Path.GetExtension(fileName);
            var stem = fileName[..^extension.Length];
            var match = CounterPattern.Match(stem);
            if (!match.Success || match.Index == 0)
            {
                original = fileName;
                counter = 0;
                return false;
            }

            counter = int.Parse(match.Groups["n"].Value, CultureInfo.InvariantCulture);
            original = stem[..match.Index] + extension;
            return true;
        }

        /// <summary><c>a-edited.jpg</c> → <c>a.jpg</c> (localized suffixes).</summary>
        private static bool TryStripEdited(string fileName, out string original)
        {
            var extension = Path.GetExtension(fileName);
            var stem = fileName[..^extension.Length];
            foreach (var suffix in EditedSuffixes)
            {
                if (stem.Length > suffix.Length && stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    original = stem[..^suffix.Length] + extension;
                    return true;
                }
            }

            original = fileName;
            return false;
        }

        private static string Normalize(string fullName) =>
            fullName.Replace('\\', '/').Normalize(NormalizationForm.FormC);

        private static (string Directory, string FileName) Split(string fullName)
        {
            var slash = fullName.LastIndexOf('/');
            return slash < 0 ? (string.Empty, fullName) : (fullName[..slash], fullName[(slash + 1)..]);
        }
    }

    /// <summary>Parses a Takeout sidecar JSON; a malformed file yields an empty seed so
    /// the photo itself still imports.</summary>
    private static PhotoImportSeed ParseSidecar(ZipArchiveEntry entry)
    {
        try
        {
            using var stream = entry.Open();
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;

            var (latitude, longitude) = Gps(root);
            return new PhotoImportSeed(
                FirstTimestamp(root, "photoTakenTime") ?? FirstTimestamp(root, "creationTime"),
                latitude,
                longitude,
                StringOrNull(root, "title"),
                StringOrNull(root, "description"));
        }
        catch (JsonException)
        {
            return PhotoImportSeed.Empty;
        }
    }

    private static DateTimeOffset? FirstTimestamp(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var container)
            || container.ValueKind != JsonValueKind.Object
            || !container.TryGetProperty("timestamp", out var timestamp)
            || timestamp.ValueKind != JsonValueKind.String
            || !long.TryParse(timestamp.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
            || seconds <= 0)
        {
            return null;
        }

        return DateTimeOffset.FromUnixTimeSeconds(seconds);
    }

    private static (double? Latitude, double? Longitude) Gps(JsonElement root)
    {
        // geoDataExif mirrors the file's EXIF GPS and is the more precise of the two.
        foreach (var containerName in (ReadOnlySpan<string>)["geoDataExif", "geoData"])
        {
            if (!root.TryGetProperty(containerName, out var geo) || geo.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var latitude = DoubleOrNull(geo, "latitude");
            var longitude = DoubleOrNull(geo, "longitude");
            // Takeout encodes "no location" as (0, 0).
            if ((latitude is null || latitude == 0) && (longitude is null || longitude == 0))
            {
                continue;
            }

            return (latitude, longitude);
        }

        return (null, null);
    }

    private static string? StringOrNull(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private static double? DoubleOrNull(JsonElement container, string propertyName)
    {
        if (!container.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDouble(out var number) => number,
            _ => null,
        };
    }

    /// <summary>Extracts a full date from a <c>YYYY-MM-DD</c> folder segment, or null.
    /// Year-only folders deliberately yield nothing (see <see cref="FolderDatePattern"/>).</summary>
    public static DateTimeOffset? FolderDate(string entryFullName)
    {
        var match = FolderDatePattern.Match(entryFullName.Replace('\\', '/'));
        if (!match.Success)
        {
            return null;
        }

        var year = int.Parse(match.Groups["year"].Value, CultureInfo.InvariantCulture);
        var month = int.Parse(match.Groups["month"].Value, CultureInfo.InvariantCulture);
        var day = int.Parse(match.Groups["day"].Value, CultureInfo.InvariantCulture);

        try
        {
            return new DateTimeOffset(year, month, day, 0, 0, 0, TimeSpan.Zero);
        }
        catch (ArgumentOutOfRangeException)
        {
            // Segments like 2024-13-45 are folders, not dates — leave takenAt unset.
            return null;
        }
    }
}
