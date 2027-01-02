using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Gelato.Config;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Gelato.Services;

/// <summary>
/// The Status tab as plain text for an issue report, which is public.
/// </summary>
/// <remarks>
/// Every line is put together here from switches, numbers and fixed words. Nothing somebody typed
/// or named gets in: no URL, host, key, path, title, user, library, catalog or plugin name, and no
/// error text. A new field goes in by being written here, never by listing what an object has.
/// </remarks>
public sealed class HealthReport(
    HealthService health,
    LibraryFolderService folders,
    Timings timings,
    ILibraryManager libraryManager,
    IServerApplicationHost appHost
)
{
    /// <summary>How many of each operation are listed with their parts.</summary>
    private const int Listed = 4;

    private static string Name(TimedOperation operation) =>
        operation switch
        {
            TimedOperation.Search => "search",
            TimedOperation.OpenMovie => "open a movie from search",
            TimedOperation.OpenSeries => "open a series from search",
            TimedOperation.Streams => "stream lookup",
            TimedOperation.Playback => "start a playback",
            TimedOperation.VideoStart => "first piece of a video",
            TimedOperation.Jump => "jump in a video",
            TimedOperation.Preview => "scrubbing preview",
            TimedOperation.Probe => "probe",
            TimedOperation.RemuxDb => "RemuxDB lookup",
            TimedOperation.Subtitles => "subtitle lookup",
            TimedOperation.CatalogImport => "catalog import",
            _ => "other",
        };

    private static string Name(TimedPhase phase) =>
        phase switch
        {
            TimedPhase.NextStream => "next stream",
            _ => phase.ToString().ToLowerInvariant(),
        };

    public async Task<string> BuildAsync()
    {
        var problems = health.CheckLibraries().ToList();
        problems.AddRange(await health.CheckAddonsAsync().ConfigureAwait(false));

        var text = new StringBuilder();
        void Line(FormattableString line) =>
            text.Append(line.ToString(CultureInfo.InvariantCulture)).Append('\n');

        Line($"Gelato {typeof(HealthReport).Assembly.GetName().Version}, Jellyfin {appHost.ApplicationVersionString}");
        Line($"{Platform()}");

        var cfg = GelatoPlugin.Instance!.Configuration;
        Line($"");
        Line($"Settings");
        foreach (var (name, value) in Settings(cfg))
            Line($"- {name}: {value}");

        var libraries = libraryManager.GetVirtualFolders();
        Line($"");
        Line($"Libraries");
        var own = folders.GetLibraries().Where(l => l.GelatoPath is not null).Select(l => l.Id).ToHashSet();
        for (var i = 0; i < libraries.Count; i++)
        {
            var library = libraries[i];
            // Music, collections and the like are none of Gelato's.
            if (
                library.CollectionType
                is not (null or CollectionTypeOptions.movies or CollectionTypeOptions.tvshows or CollectionTypeOptions.mixed)
            )
                continue;

            var gelato = own.Contains(library.ItemId);
            var others = library.Locations.Length - (gelato ? 1 : 0);
            Line(
                $"- library {i + 1}: {library.CollectionType?.ToString() ?? "mixed"}, Gelato folder {YesNo(gelato)}, other folders {others}, Gelato as a source: {string.Join(", ", health.DescribeSources(library))}"
            );
        }

        Line($"");
        Line($"Found");
        foreach (var problem in problems)
            Line($"- {Describe(problem, libraries)}");
        if (problems.Count == 0)
            Line($"- nothing");

        var counts = health.GetCounts();
        Line($"");
        Line($"Numbers");
        Line($"- streamed: {counts.Streamed.Movies} movies, {counts.Streamed.Series} series, {counts.Streamed.Episodes} episodes");
        Line($"- files: {counts.Files.Movies} movies, {counts.Files.Series} series, {counts.Files.Episodes} episodes");
        Line($"- stored streams: {counts.Versions}, with media info {counts.VersionsWithInfo}");
        Line($"- opened from search, not played: {counts.OpenedNotPlayed}");
        if (health.GetHidden() is { } hidden)
            Line($"- hidden as unreleased: {hidden.Movies} movies, {hidden.Series} series, {hidden.Episodes} episodes");
        var import = health.GetImport();
        Line(
            $"- last catalog import: {(import.Running ? "running" : import.LastEnd is { } end ? $"{Math.Max(0, (DateTime.UtcNow - end).TotalHours).ToString("0", CultureInfo.InvariantCulture)} h ago" : "none recorded")}{(import.LastStatus is null ? "" : ", " + import.LastStatus)}"
        );

        AddTimes(Line);

        return text.ToString();
    }

    /// <summary>A table, which GitHub draws as one, and the last ones that have parts.</summary>
    private void AddTimes(Action<FormattableString> line)
    {
        var all = timings.Summarize();
        line($"");
        if (all.Count == 0)
        {
            line($"Times since the last restart: none");
            return;
        }

        static string Ms(int? value) => value is null ? "-" : $"{Number(value)} ms";
        static string Number(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "-";

        line($"Times since the last restart (median and p95 of the last 100 of each)");
        line($"");
        line($"| {"",-35} | {"count",6} | {"median",9} | {"p95",9} | {"failed",6} | {"timed out",9} |");
        line($"| :{new string('-', 34)} | {new string('-', 5)}: | {new string('-', 8)}: | {new string('-', 8)}: | {new string('-', 5)}: | {new string('-', 8)}: |");
        foreach (var t in all)
        {
            var name = Name(t.Operation) + (t.Waited ? "" : ", background");
            line($"| {name,-35} | {t.Count,6} | {Ms(t.Median),9} | {Ms(t.P95),9} | {t.Failed,6} | {t.TimedOut,9} |");
        }

        line($"");
        line($"The last ones, with the parts in ms");
        var last = all.Select(t => t.Operation)
            .Distinct()
            .SelectMany(o =>
                timings.Read(o).Where(t => t.Phases.Count > 0).TakeLast(Listed).Select(t => (Operation: o, Timed: t))
            );
        foreach (var (operation, t) in last)
        {
            var parts = t.Phases.Select(p => (Name: Name(p.Phase), Ms: Timings.Milliseconds(p.Time))).ToList();
            parts.RemoveAll(p => p.Ms == 0);
            var total = Timings.Milliseconds(t.Total);
            // Jellyfin's own share, where the parts are only what Gelato did.
            var rest = total - parts.Sum(p => p.Ms);
            if (rest > parts.Count)
                parts.Add(("rest", rest));
            var found = t.Streams is { } s ? $", {Number(s.Streams)} streams, {Number(s.Torrents)} torrents skipped" : "";
            var result = t.Result switch
            {
                TimedResult.Failed => ", failed",
                TimedResult.TimedOut => ", timed out",
                _ => "",
            };
            line(
                $"- {Name(operation)}: {total} ms ({string.Join(", ", parts.Select(p => p.Name + " " + Number(p.Ms)))}){found}{result}{(t.Waited ? "" : ", in the background")}"
            );
        }
    }

    private static string Platform()
    {
        var system =
            OperatingSystem.IsWindows() ? "Windows"
            : OperatingSystem.IsMacOS() ? "macOS"
            : OperatingSystem.IsLinux() ? "Linux"
            : "Other system";
        var container =
            Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true"
            || File.Exists("/.dockerenv");
        return $"{system} {RuntimeInformation.OSArchitecture}{(container ? ", in a container" : "")}";
    }

    private static string YesNo(bool value) => value ? "yes" : "no";

    private static string OnOff(bool value) => value ? "on" : "off";

    private static IEnumerable<(string Name, string Value)> Settings(PluginConfiguration cfg)
    {
        static string Number(double value) => value.ToString(CultureInfo.InvariantCulture);

        yield return ("addon set", YesNo(!string.IsNullOrWhiteSpace(cfg.Url)));
        yield return ("addon search", OnOff(!cfg.DisableSearch));
        yield return ("own files first in search", OnOff(cfg.SearchFilesFirst));
        yield return ("stream lookup kept for", Number(cfg.StreamTTL) + " s");
        yield return ("streams for own media", OnOff(cfg.EnableMixed));
        yield return (
            "extend own series",
            OnOff(cfg.ExtendLocalSeriesTrees) + $", {Number(cfg.ExtendLocalSeriesTreesExcept.Count)} folders left out"
        );
        yield return (
            "hide unreleased",
            OnOff(cfg.FilterUnreleased) + $", {Number(cfg.FilterUnreleasedBufferDays)} days more"
        );
        yield return ("add opened search results", cfg.AddSearchTitles.ToString());
        yield return ("lazy images", OnOff(cfg.LazyImages));
        yield return ("RemuxDB", OnOff(cfg.RemuxDbEnabled));
        yield return ("probe ahead", OnOff(cfg.PreProbe));
        yield return ("previews filled during playback", OnOff(cfg.FillPreviews));
        yield return ("try the next stream", OnOff(cfg.PlaybackFailover));
        yield return ("local network streams", OnOff(cfg.AllowLocalNetworkStreams));
        yield return ("streaming server set", YesNo(!string.IsNullOrWhiteSpace(cfg.StreamingServerUrl)));
        yield return ("Gelato folder set", YesNo(!string.IsNullOrWhiteSpace(cfg.BasePath)));
        yield return (
            "catalogs",
            $"{Number(cfg.Catalogs.Count(c => c.Enabled))} of {Number(cfg.Catalogs.Count)} on, {Number(cfg.Catalogs.Count(c => c.Enabled && !string.IsNullOrWhiteSpace(c.Path)))} with a library of their own"
        );
        yield return ("users with settings of their own", Number(cfg.UserConfigs.Count));
    }

    private static string Describe(HealthProblem problem, List<VirtualFolderInfo> libraries)
    {
        var parts = new List<string>
        {
            (problem.Tip ? "tip" : problem.Severe ? "problem" : "warning") + " " + problem.Code,
        };
        if (problem.Kind is "movie" or "series")
            parts.Add(problem.Kind);
        var library = libraries.FindIndex(l => l.ItemId == problem.LibraryId);
        if (library >= 0)
            parts.Add($"library {library + 1}");
        if (problem.Users is { Count: > 0 } users)
            parts.Add($"{users.Count} users");
        if (problem.Catalogs is { Count: > 0 } catalogs)
            parts.Add($"{catalogs.Count} catalogs");
        if (problem.Types is { Count: > 0 } types)
            parts.Add("details of " + string.Join("/", types));
        if (problem.ImageTypes is { Count: > 0 } images)
            parts.Add("pictures of " + string.Join("/", images));
        if (problem.Versions is { } versions)
            parts.Add($"{versions.Titles} titles, {versions.Full} at the limit, most {versions.Most}");
        if (problem.Torrents is { } torrents)
            parts.Add($"{torrents.Without} of {torrents.Titles} titles");
        // The other details are a folder, or the name of another source.
        if (problem.Code is "addon-down" or "wrong-type" or "slow-streams" && problem.Detail is { } detail)
            parts.Add(detail);
        return string.Join(", ", parts);
    }
}
