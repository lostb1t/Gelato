using System.Text.Json;
using Gelato.Config;
using Gelato.Decorators;
using Gelato.ScheduledTasks;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.BaseItemManager;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Gelato.Services;

/// <summary>
/// One thing the Status tab reports. The page has the words for each <paramref name="Code"/>
/// (Config/gelato-status.js), so they read like the rest of it.
/// </summary>
/// <param name="Severe">Whether something does not work at all, not just worse.</param>
/// <param name="Tip">Whether nothing is wrong and it could only be better.</param>
/// <param name="Kind">"movie" or "series" where it concerns one of them.</param>
/// <param name="Library">The Jellyfin library concerned, or the one the fix picks.</param>
/// <param name="Path">The folder concerned.</param>
/// <param name="Users">The users whose own setting it is; empty for everyone's.</param>
/// <param name="Catalogs">The catalogs concerned.</param>
/// <param name="Detail">What else the text needs: a status, a date, a library's type.</param>
/// <param name="Types">The item types whose metadata downloaders it is about.</param>
/// <param name="ImageTypes">The item types whose image fetchers it is about.</param>
/// <param name="Versions">The counts behind a tip about versions.</param>
/// <param name="Lookups">The stream lookups behind a tip about slow ones.</param>
/// <param name="Torrents">The counts behind a tip about torrents.</param>
/// <param name="CanFix">Whether <see cref="HealthService.Fix"/> has one safe thing to do about it.</param>
public sealed record HealthProblem(
    string Code,
    bool Severe,
    string? Kind = null,
    string? Library = null,
    string? Path = null,
    IReadOnlyList<string>? Users = null,
    IReadOnlyList<string>? Catalogs = null,
    string? Detail = null,
    bool Tip = false,
    string? LibraryId = null,
    IReadOnlyList<string>? Types = null,
    IReadOnlyList<string>? ImageTypes = null,
    ManyVersions? Versions = null,
    HealthLookups? Lookups = null,
    HealthTorrents? Torrents = null,
    bool CanFix = false
);

/// <summary>How long a page waited for a title's streams, over the last lookups.</summary>
/// <param name="Count">The lookups it is worked out from.</param>
/// <param name="Milliseconds">The median.</param>
/// <param name="Mostly">Where most of the time went: addon, hosts, rows, remuxdb or save.</param>
public sealed record HealthLookups(int Count, int Milliseconds, string Mostly);

/// <summary>Titles whose streams were looked up, and the ones that got torrents only.</summary>
public sealed record HealthTorrents(int Titles, int Without);

/// <summary>Which problem to fix. What is done about it is worked out here, not sent along.</summary>
public sealed record HealthFixRequest(string Code, string? Kind, string? LibraryId);

/// <summary>What the last run of the Import Catalogs task did.</summary>
public sealed record HealthImport(int Catalogs, bool Running, DateTime? LastEnd, string? LastStatus);

/// <summary>
/// The settings page's Status tab: what is set up in a way that does not work, and a few counts.
/// Worked out when it is asked for, from the saved settings. Only <see cref="Fix"/> changes
/// anything, one problem at a time.
/// </summary>
public sealed class HealthService(
    ILibraryManager libraryManager,
    IUserManager userManager,
    ITaskManager taskManager,
    IBaseItemManager baseItemManager,
    IProviderManager providerManager,
    GelatoManager manager,
    LibraryFolderService folders,
    GelatoItemRepository repository,
    Timings timings,
    ItemIdLookup lookup,
    GelatoCache cache,
    IHttpClientFactory http,
    ILoggerFactory loggerFactory
)
{
    /// <summary>How long the Status tab waits for the addon; a search gives it 30 s.</summary>
    private static readonly TimeSpan AddonTimeout = TimeSpan.FromSeconds(10);

    private const string ProviderName = "Gelato";

    /// <summary>
    /// How many titles with more than <see cref="ItemIdLookup.ManyLinks"/> versions, or with all
    /// Gelato keeps, make the addon's result limit worth a tip: more than the odd popular movie.
    /// The purge clears the versions every week, and a household's library held 11 opened titles.
    /// </summary>
    private const int TipTitles = 5;

    private const int TipFullTitles = 3;

    /// <summary>
    /// The lookups the usual time is worked out from, how many it takes to say one, and to call it
    /// slow. An addon answers in 0.5 to 2 s, one with many sources in more: what is reported is
    /// what nobody would call normal.
    /// </summary>
    private const int LastLookups = 20;

    private const int EnoughLookups = 5;

    private const int EnoughSlowLookups = 8;

    private const int SlowMilliseconds = 5000;

    /// <summary>The titles without a playable stream that are no coincidence.</summary>
    private const int TipTorrentTitles = 3;

    private readonly ILogger<HealthService> _log = loggerFactory.CreateLogger<HealthService>();

    /// <summary>A folder the settings name for a kind of title, and who named it.</summary>
    private sealed class FolderUse(string path, BaseItemKind kind)
    {
        public string Path { get; } = path;
        public BaseItemKind Kind { get; } = kind;

        /// <summary>Whether it is the folder for everyone.</summary>
        public bool Default { get; set; }
        public List<Jellyfin.Database.Implementations.Entities.User> Users { get; } = [];
        public List<string> Catalogs { get; } = [];
    }

    /// <summary>What is wrong with the folders, the libraries and the import.</summary>
    public IReadOnlyList<HealthProblem> CheckLibraries()
    {
        var cfg = GelatoPlugin.Instance!.Configuration;
        var problems = new List<HealthProblem>();
        var libraries = libraryManager.GetVirtualFolders();
        // Library -> the kinds Gelato puts into it, to look at each library's options once.
        var used = new Dictionary<string, (Folder Folder, HashSet<BaseItemKind> Kinds)>();
        // The kinds whose folder for everyone works.
        var working = new HashSet<string>();

        foreach (var use in FolderUses(cfg, problems))
        {
            var library = libraries.FirstOrDefault(v => v.Locations.Any(l => IsIn(use.Path, l)));
            var folder = manager.FindLibraryFolder(use.Path);
            var found = Check(use, library, folder);
            if (found is not null)
                problems.Add(found);
            else if (use.Default)
                working.Add(KindName(use.Kind));

            if (library is null || folder is null || found is { Severe: true })
                continue;

            CheckAccess(use, library, problems);
            if (!manager.LibraryTakes(folder, use.Kind))
                continue;
            if (!used.TryGetValue(library.ItemId, out var entry))
                used[library.ItemId] = entry = (folder, []);
            entry.Kinds.Add(use.Kind);
        }

        if (used.Count > 0)
        {
            var installed = InstalledSources();
            foreach (var (id, (folder, kinds)) in used)
            {
                var library = libraries.First(v => v.ItemId == id);
                var options = libraryManager.GetLibraryOptions(folder);
                CheckSources(library, options, kinds, installed, problems);
                // Streams get their scrubbing previews where the library has them on (InstantTrickplay).
                if (!options.EnableTrickplayImageExtraction)
                    problems.Add(
                        new HealthProblem(
                            "previews-off",
                            false,
                            Library: library.Name,
                            LibraryId: library.ItemId,
                            Tip: true
                        )
                    );
            }
        }

        CheckImport(cfg, problems);
        CheckVersions(problems);
        CheckLookups(cfg, problems);
        return problems.ConvertAll(p => WithFix(p, working, libraries));
    }

    /// <summary>
    /// Marks the problem when one thing solves it that moves no title and deletes nothing. Where the
    /// answer is the user's (which of two libraries, whose folder, what the addon offers) it stays
    /// an explanation.
    /// </summary>
    private static HealthProblem WithFix(
        HealthProblem problem,
        HashSet<string> working,
        List<VirtualFolderInfo> libraries
    )
    {
        switch (problem.Code)
        {
            case "no-folder" when problem.Users is not null:
                return problem with { CanFix = working.Contains(problem.Kind!) };
            case "no-folder"
            or "no-library" when problem is { Severe: true, Users: null }:
                // The one library there is for the kind; with two it is the user's pick.
                var type =
                    problem.Kind == "series"
                        ? CollectionTypeOptions.tvshows
                        : CollectionTypeOptions.movies;
                var fitting = libraries.Where(l => l.CollectionType == type).Take(2).ToList();
                return fitting.Count == 1
                    ? problem with
                    {
                        CanFix = true,
                        Library = fitting[0].Name,
                        LibraryId = fitting[0].ItemId,
                    }
                    : problem;
            // Its titles go to the default library as it is.
            case "wrong-type":
                return problem with { CanFix = !problem.Severe };
            case "not-scanned"
            or "other-spelling"
            or "source-off"
            or "source-not-first"
            or "previews-off"
            or "import-no-schedule"
            or "import-never"
            or "import-failed"
            or "import-old":
                return problem with { CanFix = true };
            default:
                return problem;
        }
    }

    /// <summary>
    /// Does the one thing that solves a problem. The problem is looked for again first, so what
    /// happens is what the check says now, whatever the page showed.
    /// </summary>
    /// <returns>Whether there was still such a problem.</returns>
    public bool Fix(HealthFixRequest request)
    {
        var problem = CheckLibraries()
            .FirstOrDefault(p =>
                p.CanFix
                && p.Code == request.Code
                && p.Kind == request.Kind
                && p.LibraryId == request.LibraryId
            );
        if (problem is null)
            return false;

        switch (problem.Code)
        {
            case "no-folder" when problem.Users is not null:
                ChangePaths(problem, (cfg, _) => problem.Kind == "series" ? cfg.SeriesPath : cfg.MoviePath);
                break;
            case "no-folder"
            or "no-library":
                var folder = folders.EnsureFolder(problem.LibraryId!);
                ChangePaths(problem, (_, _) => folder);
                break;
            case "other-spelling":
                ChangePaths(problem, (_, _) => problem.Detail!);
                break;
            case "wrong-type":
                ChangePaths(problem, (_, _) => "");
                break;
            case "not-scanned":
                GelatoManager.SeedFolder(problem.Path!);
                libraryManager.QueueLibraryScan();
                break;
            case "source-off"
            or "source-not-first":
                PutGelatoFirst(problem);
                break;
            case "previews-off":
                TurnPreviewsOn(problem);
                break;
            case "import-no-schedule":
                var task = ImportTask()!;
                task.Triggers = [.. task.ScheduledTask.GetDefaultTriggers()];
                break;
            default:
                taskManager.QueueIfNotRunning<GelatoCatalogItemsSyncTask>();
                break;
        }

        _log.LogInformation(
            "Status: fixed {Code} {Kind} {Library}",
            problem.Code,
            problem.Kind,
            problem.Library
        );
        return true;
    }

    /// <summary>
    /// Saves another folder wherever the settings name the problem's one for its kind, the way a
    /// save of the settings page does.
    /// </summary>
    private void ChangePaths(HealthProblem problem, Func<PluginConfiguration, string, string> path)
    {
        var cfg = GelatoPlugin.Instance!.Configuration;
        var series = problem.Kind == "series";
        var old = problem.Path ?? "";
        bool Same(string? p) => string.Equals(p?.Trim() ?? "", old.Trim(), StringComparison.Ordinal);

        // For everyone, unless it is some users' own.
        if (problem.Users is null)
        {
            if (series && Same(cfg.SeriesPath))
                cfg.SeriesPath = path(cfg, old);
            else if (!series && Same(cfg.MoviePath))
                cfg.MoviePath = path(cfg, old);
        }

        foreach (var user in cfg.UserConfigs)
        {
            // One without a folder is only given one when that is the problem.
            if (
                old.Length == 0
                && problem.Users?.Contains(userManager.GetUserById(user.UserId)?.Username ?? "")
                    != true
            )
                continue;
            if (series && Same(user.SeriesPath))
                user.SeriesPath = path(cfg, old);
            else if (!series && Same(user.MoviePath))
                user.MoviePath = path(cfg, old);
        }

        foreach (var catalog in cfg.Catalogs)
        {
            if (old.Length > 0 && Same(catalog.Path) && (catalog.Type == "series") == series)
                catalog.Path = path(cfg, old);
        }

        GelatoPlugin.Instance.UpdateConfiguration(cfg);
    }

    private static string KindName(BaseItemKind kind) =>
        kind == BaseItemKind.Series ? "series" : "movie";

    /// <summary>
    /// The folders the settings name, each once per kind. One that is not named where it has to be
    /// (a user's override does not fall back to everyone's folder) is reported right away.
    /// </summary>
    private List<FolderUse> FolderUses(PluginConfiguration cfg, List<HealthProblem> problems)
    {
        var uses = new List<FolderUse>();

        FolderUse Use(string path, BaseItemKind kind)
        {
            var use = uses.FirstOrDefault(u =>
                u.Kind == kind && string.Equals(u.Path, path, StringComparison.Ordinal)
            );
            if (use is null)
                uses.Add(use = new FolderUse(path, kind));
            return use;
        }

        foreach (var kind in new[] { BaseItemKind.Movie, BaseItemKind.Series })
        {
            var series = kind == BaseItemKind.Series;
            var path = series ? cfg.SeriesPath : cfg.MoviePath;
            if (string.IsNullOrWhiteSpace(path))
                problems.Add(new HealthProblem("no-folder", true, KindName(kind)));
            else
                Use(path, kind).Default = true;

            var without = new List<string>();
            foreach (var config in cfg.UserConfigs)
            {
                // Without the addon's search, a user puts nothing anywhere.
                if (config.DisableSearch || userManager.GetUserById(config.UserId) is not { } user)
                    continue;

                var own = series ? config.SeriesPath : config.MoviePath;
                if (string.IsNullOrWhiteSpace(own))
                    without.Add(user.Username);
                else
                    Use(own, kind).Users.Add(user);
            }

            if (without.Count > 0)
                problems.Add(new HealthProblem("no-folder", true, KindName(kind), Users: without));
        }

        foreach (var catalog in cfg.Catalogs)
        {
            if (!catalog.Enabled || string.IsNullOrWhiteSpace(catalog.Path))
                continue;

            // A catalog of both ("all", "anime") goes by what each title is.
            if (catalog.Type is "movie" or "series")
            {
                var kind = catalog.Type == "series" ? BaseItemKind.Series : BaseItemKind.Movie;
                Use(catalog.Path, kind).Catalogs.Add(catalog.Name);
            }
            else if (manager.FindLibraryFolder(catalog.Path) is null)
            {
                Use(catalog.Path, BaseItemKind.Movie).Catalogs.Add(catalog.Name);
            }
        }

        return uses;
    }

    /// <summary>The first thing that keeps titles out of the folder, if any.</summary>
    private HealthProblem? Check(FolderUse use, VirtualFolderInfo? library, Folder? folder)
    {
        // A catalog whose folder does not work uses everyone's folder instead.
        var severe = use.Default || use.Users.Count > 0;
        HealthProblem Problem(string code, string? detail = null) =>
            new(
                code,
                severe,
                KindName(use.Kind),
                library?.Name,
                use.Path,
                use.Default ? null : use.Users.Select(u => u.Username).ToList(),
                use.Catalogs,
                detail,
                LibraryId: library?.ItemId
            );

        // A catalog's folder works without its seed file, the others stop everything
        // (GelatoManager.TryGetFolder).
        if (severe && !CanSeed(use.Path))
            return Problem("not-writable");
        if (library is null)
            return Problem("no-library");
        if (folder is null)
        {
            var location = library.Locations.FirstOrDefault(l => SamePath(l, use.Path));
            // The folder is looked up by its exact path: one typed with a slash at the end is
            // another one to Jellyfin.
            return location is not null && location != use.Path
                ? Problem("other-spelling", location)
                : Problem("not-scanned");
        }

        return manager.LibraryTakes(folder, use.Kind)
            ? null
            : Problem("wrong-type", library.CollectionType?.ToString());
    }

    /// <summary>Users whose own folder is in a library they may not open.</summary>
    private static void CheckAccess(
        FolderUse use,
        VirtualFolderInfo library,
        List<HealthProblem> problems
    )
    {
        if (!Guid.TryParse(library.ItemId, out var id))
            return;

        var shutOut = use
            .Users.Where(u =>
                !u.HasPermission(PermissionKind.EnableAllFolders)
                && !u.GetPreferenceValues<Guid>(PreferenceKind.EnabledFolders).Contains(id)
            )
            .Select(u => u.Username)
            .ToList();
        if (shutOut.Count > 0)
        {
            problems.Add(
                new HealthProblem(
                    "no-access",
                    true,
                    KindName(use.Kind),
                    library.Name,
                    Users: shutOut,
                    LibraryId: library.ItemId
                )
            );
        }
    }

    /// <summary>The item types of a kind, in the order a library's settings list them.</summary>
    private static string[] TypesOf(BaseItemKind kind) =>
        kind == BaseItemKind.Movie
            ? [nameof(Movie)]
            : [nameof(Series), nameof(Season), nameof(Episode)];

    /// <summary>The names of the metadata downloaders and image fetchers there are, per type.</summary>
    private Dictionary<string, (string[] Metadata, string[] Images)> InstalledSources() =>
        providerManager
            .GetAllMetadataPlugins()
            .ToDictionary(
                s => s.ItemType,
                s =>
                {
                    string[] Named(MetadataPluginType type) =>
                        s.Plugins.Where(p => p.Type == type).Select(p => p.Name).Distinct().ToArray();
                    return (
                        Named(MetadataPluginType.MetadataFetcher),
                        Named(MetadataPluginType.ImageFetcher)
                    );
                }
            );

    /// <summary>
    /// Whether Gelato is on, and first, among the metadata downloaders and image fetchers of the
    /// library, for each type it has a provider for. A library whose settings were never saved has
    /// none for its types: Jellyfin then runs all of them, Gelato first.
    /// </summary>
    private void CheckSources(
        VirtualFolderInfo library,
        LibraryOptions options,
        HashSet<BaseItemKind> kinds,
        Dictionary<string, (string[] Metadata, string[] Images)> installed,
        List<HealthProblem> problems
    )
    {
        var off = (Types: new List<string>(), Images: new List<string>());
        var late = (Types: new List<string>(), Images: new List<string>());
        string? first = null;

        foreach (var type in kinds.Order().SelectMany(TypesOf))
        {
            if (!installed.TryGetValue(type, out var sources))
                continue;

            void Look(bool images, List<string> isOff, List<string> isLate)
            {
                var (state, before) = StateOf(type, images, options, sources);
                if (state == "off")
                    isOff.Add(type);
                if (state == "not first")
                {
                    isLate.Add(type);
                    first ??= before;
                }
            }

            Look(false, off.Types, late.Types);
            Look(true, off.Images, late.Images);
        }

        void Add(string code, (List<string> Types, List<string> Images) found, bool tip, string? detail)
        {
            if (found.Types.Count + found.Images.Count == 0)
                return;
            problems.Add(
                new HealthProblem(
                    code,
                    false,
                    Library: library.Name,
                    LibraryId: library.ItemId,
                    Detail: detail,
                    Types: found.Types,
                    ImageTypes: found.Images,
                    Tip: tip
                )
            );
        }

        Add("source-off", off, false, null);
        Add("source-not-first", late, true, first);
    }

    /// <summary>
    /// Whether Gelato is "off", "not first" or "first" for a type of a library, with the source that
    /// comes before it; null for a type it has no provider for.
    /// </summary>
    private (string? State, string? Before) StateOf(
        string type,
        bool images,
        LibraryOptions options,
        (string[] Metadata, string[] Images) installed
    )
    {
        var saved = options.GetTypeOptions(type);
        var names = images ? installed.Images : installed.Metadata;
        if (!names.Contains(ProviderName))
            return (null, null);

        var on = images
            ? baseItemManager.IsImageFetcherEnabled(Sample(type), saved, ProviderName)
            : baseItemManager.IsMetadataFetcherEnabled(Sample(type), saved, ProviderName);
        if (!on)
            return ("off", null);

        var before = images
            ? Before(saved?.ImageFetcherOrder, saved?.ImageFetchers, names)
            : Before(saved?.MetadataFetcherOrder, saved?.MetadataFetchers, names);
        return before is null ? ("first", null) : ("not first", before);
    }

    /// <summary>Gelato's state per type of a library, for the report.</summary>
    public IEnumerable<string> DescribeSources(VirtualFolderInfo library)
    {
        if (
            !Guid.TryParse(library.ItemId, out var id)
            || libraryManager.GetItemById(id) is not CollectionFolder folder
        )
            yield break;

        var options = folder.GetLibraryOptions();
        var installed = InstalledSources();
        BaseItemKind[] kinds = library.CollectionType switch
        {
            CollectionTypeOptions.movies => [BaseItemKind.Movie],
            CollectionTypeOptions.tvshows => [BaseItemKind.Series],
            _ => [BaseItemKind.Movie, BaseItemKind.Series],
        };
        foreach (var type in kinds.SelectMany(TypesOf))
        {
            foreach (var images in new[] { false, true })
            {
                var (state, _) = StateOf(type, images, options, installed[type]);
                if (state is not null)
                {
                    var defaults = options.GetTypeOptions(type) is null ? " (never saved)" : "";
                    yield return $"{type}{(images ? " pictures" : "")} {state}{defaults}";
                }
            }
        }
    }

    private static BaseItem Sample(string type) =>
        type switch
        {
            nameof(Movie) => new Movie(),
            nameof(Series) => new Series(),
            nameof(Season) => new Season(),
            _ => new Episode(),
        };

    /// <summary>
    /// The first source that is on and comes before Gelato, by the order Jellyfin sorts them with:
    /// one that is not in the list comes after all that are.
    /// </summary>
    private static string? Before(string[]? order, string[]? on, string[] installed)
    {
        if (order is null || on is null)
            return null;

        var gelato = Array.IndexOf(order, ProviderName);
        return order
            .Take(gelato < 0 ? order.Length : gelato)
            .FirstOrDefault(n =>
                on.Contains(n, StringComparer.OrdinalIgnoreCase) && installed.Contains(n)
            );
    }

    /// <summary>The problem's library, and a copy of its options: Jellyfin hands out the ones it works with.</summary>
    private (CollectionFolder Library, LibraryOptions Options) OptionsOf(HealthProblem problem)
    {
        if (libraryManager.GetItemById(Guid.Parse(problem.LibraryId!)) is not CollectionFolder library)
            throw new ArgumentException($"No library {problem.Library}");

        var options = JsonSerializer.Deserialize<LibraryOptions>(
            JsonSerializer.SerializeToUtf8Bytes(library.GetLibraryOptions())
        )!;
        return (library, options);
    }

    /// <summary>Turns the library's trickplay images on, and changes nothing else in its settings.</summary>
    private void TurnPreviewsOn(HealthProblem problem)
    {
        var (library, options) = OptionsOf(problem);
        options.EnableTrickplayImageExtraction = true;
        library.UpdateLibraryOptions(options);
    }

    /// <summary>
    /// Turns Gelato on and puts it first for the types the problem names. The other sources keep
    /// their state and order, and nothing else in the library's settings changes.
    /// </summary>
    private void PutGelatoFirst(HealthProblem problem)
    {
        var (library, options) = OptionsOf(problem);
        var installed = InstalledSources();

        static string[] First(string[] names) =>
            [
                ProviderName,
                .. names.Where(n => !string.Equals(n, ProviderName, StringComparison.OrdinalIgnoreCase)),
            ];

        TypeOptions Saved(string type)
        {
            if (options.GetTypeOptions(type) is { } saved)
                return saved;

            // None saved: what runs now is what the server's own settings leave on.
            var sample = Sample(type);
            var metadata = installed[type]
                .Metadata.Where(n => baseItemManager.IsMetadataFetcherEnabled(sample, null, n))
                .ToArray();
            var images = installed[type]
                .Images.Where(n => baseItemManager.IsImageFetcherEnabled(sample, null, n))
                .ToArray();
            saved = new TypeOptions
            {
                Type = type,
                MetadataFetchers = metadata,
                MetadataFetcherOrder = metadata,
                ImageFetchers = images,
                ImageFetcherOrder = images,
            };
            options.TypeOptions = [.. options.TypeOptions, saved];
            return saved;
        }

        foreach (var type in problem.Types ?? [])
        {
            var saved = Saved(type);
            saved.MetadataFetchers = First(saved.MetadataFetchers);
            saved.MetadataFetcherOrder = First(saved.MetadataFetcherOrder);
        }

        foreach (var type in problem.ImageTypes ?? [])
        {
            var saved = Saved(type);
            saved.ImageFetchers = First(saved.ImageFetchers);
            saved.ImageFetcherOrder = First(saved.ImageFetcherOrder);
        }

        library.UpdateLibraryOptions(options);
    }

    /// <summary>Whether the addon lists so many streams that a limit there would help.</summary>
    private void CheckVersions(List<HealthProblem> problems)
    {
        var versions = lookup.CountManyVersions(GelatoManager.MaxVersions);
        if (versions.Titles >= TipTitles || versions.Full >= TipFullTitles)
            problems.Add(new HealthProblem("many-versions", false, Tip: true, Versions: versions));
    }

    /// <summary>
    /// How long opened pages usually waited for their streams since the last restart, or null while
    /// there are too few to say.
    /// </summary>
    private HealthLookups? GetLookups()
    {
        var waited = timings
            .Read(TimedOperation.Streams)
            .Where(s => s is { Waited: true, Result: TimedResult.Done })
            .TakeLast(LastLookups)
            .ToList();
        if (waited.Count < EnoughLookups)
            return null;

        var mostly = waited
            .SelectMany(s => s.Phases)
            .GroupBy(p => p.Phase)
            .MaxBy(g => g.Sum(p => p.Time.TotalMilliseconds))!
            .Key;
        return new HealthLookups(
            waited.Count,
            Timings.Milliseconds(waited.Select(s => s.Total).Order().ElementAt(waited.Count / 2)),
            mostly.ToString().ToLowerInvariant()
        );
    }

    /// <summary>What the last stream lookups say about the addon's setup.</summary>
    private void CheckLookups(PluginConfiguration cfg, List<HealthProblem> problems)
    {
        if (GetLookups() is { Count: >= EnoughSlowLookups, Milliseconds: >= SlowMilliseconds } lookups)
            problems.Add(
                new HealthProblem("slow-streams", false, Tip: true, Detail: lookups.Mostly, Lookups: lookups)
            );

        // Skipped torrents are no loss while a title has other streams.
        if (!string.IsNullOrWhiteSpace(cfg.StreamingServerUrl))
            return;
        var titles = timings
            .Read(TimedOperation.Streams)
            .Select(s => s.Streams)
            .OfType<StreamCounts>()
            .GroupBy(s => s.Title)
            .Select(g => g.Last())
            .ToList();
        var without = titles.Count(s => s is { Streams: 0, Torrents: > 0 });
        if (without >= TipTorrentTitles && without * 4 >= titles.Count)
            problems.Add(
                new HealthProblem(
                    "torrents-only",
                    false,
                    Tip: true,
                    Torrents: new HealthTorrents(titles.Count, without)
                )
            );
    }

    /// <summary>What the unreleased filter keeps out of the listings, or null while it is off.</summary>
    public TitleCounts? GetHidden() =>
        GelatoPlugin.Instance!.Configuration is { FilterUnreleased: true } cfg
            ? lookup.CountTypes(repository.GetUnreleasedIds(cfg.FilterUnreleasedBufferDays))
            : null;

    private void CheckImport(PluginConfiguration cfg, List<HealthProblem> problems)
    {
        // Without an addon there is nothing to import, and that is said already.
        if (string.IsNullOrWhiteSpace(cfg.Url) || !cfg.Catalogs.Any(c => c.Enabled))
            return;
        if (ImportTask() is not { State: TaskState.Idle } task)
            return;

        if (task.Triggers.Count == 0)
        {
            problems.Add(new HealthProblem("import-no-schedule", false, Tip: true));
            return;
        }

        var last = task.LastExecutionResult;
        if (last is null)
        {
            // One catalog imported by hand leaves no run of the task behind, only its titles.
            if (!lookup.AnyWithProvider(GelatoManager.CatalogProviderId))
                problems.Add(new HealthProblem("import-never", false));
        }
        else if (last.Status == TaskCompletionStatus.Failed)
        {
            problems.Add(new HealthProblem("import-failed", false, Detail: Iso(last.EndTimeUtc)));
        }
        else if (DateTime.UtcNow - last.EndTimeUtc > Overdue(task.Triggers))
        {
            problems.Add(new HealthProblem("import-old", false, Detail: Iso(last.EndTimeUtc)));
        }
    }

    /// <summary>
    /// How long ago the last run may be: twice the time between two runs, and never under three
    /// days, so a server that was off for a weekend is no problem.
    /// </summary>
    private static TimeSpan Overdue(IEnumerable<TaskTriggerInfo> triggers)
    {
        var every = triggers
            .Select(t =>
                t.Type switch
                {
                    TaskTriggerInfoType.IntervalTrigger => TimeSpan.FromTicks(t.IntervalTicks ?? 0),
                    TaskTriggerInfoType.DailyTrigger => TimeSpan.FromDays(1),
                    TaskTriggerInfoType.WeeklyTrigger => TimeSpan.FromDays(7),
                    // At startup only: whenever that is.
                    _ => TimeSpan.FromDays(3650),
                }
            )
            .Min();
        return TimeSpan.FromDays(Math.Max(3, every.TotalDays * 2));
    }

    private static string Iso(DateTime utc) =>
        DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("O");

    private IScheduledTaskWorker? ImportTask() =>
        taskManager.ScheduledTasks.FirstOrDefault(t => t.ScheduledTask is GelatoCatalogItemsSyncTask);

    public HealthImport GetImport()
    {
        var task = ImportTask();
        var last = task?.LastExecutionResult;
        return new HealthImport(
            GelatoPlugin.Instance!.Configuration.Catalogs.Count(c => c.Enabled),
            task is { State: not TaskState.Idle },
            last is null ? null : DateTime.SpecifyKind(last.EndTimeUtc, DateTimeKind.Utc),
            last?.Status.ToString()
        );
    }

    public LibraryCounts GetCounts() => lookup.CountLibrary();

    /// <summary>
    /// Asks the addon, and the ones users have of their own, for their manifests: whether each
    /// answers and offers what Gelato needs. Never the URL, which carries the addon's configuration.
    /// </summary>
    public async Task<IReadOnlyList<HealthProblem>> CheckAddonsAsync()
    {
        var cfg = GelatoPlugin.Instance!.Configuration;
        var problems = new List<HealthProblem>();
        // URL -> the users who have it as their own; null for everyone's.
        var addons = new Dictionary<string, (List<string>? Users, bool Search)>();

        if (string.IsNullOrWhiteSpace(cfg.Url))
            problems.Add(new HealthProblem("addon-missing", true));
        else
            addons[cfg.GetBaseUrl()] = (null, !cfg.DisableSearch);

        foreach (var config in cfg.UserConfigs.Where(u => !string.IsNullOrWhiteSpace(u.Url)))
        {
            if (userManager.GetUserById(config.UserId) is not { } user)
                continue;

            var url = config.ApplyOverrides(cfg).GetBaseUrl();
            if (!addons.TryGetValue(url, out var addon))
                addons[url] = addon = ([], false);
            addon.Users?.Add(user.Username);
            addons[url] = (addon.Users, addon.Search || !config.DisableSearch);
        }

        var found = await Task.WhenAll(
                addons.Select(a => CheckAddonAsync(cfg, a.Key, a.Value.Users, a.Value.Search))
            )
            .ConfigureAwait(false);
        problems.AddRange(found.SelectMany(p => p));
        return problems;
    }

    private async Task<List<HealthProblem>> CheckAddonAsync(
        PluginConfiguration cfg,
        string url,
        List<string>? users,
        bool search
    )
    {
        var problems = new List<HealthProblem>();
        void Add(string code, bool severe, string? kind = null, string? detail = null) =>
            problems.Add(new HealthProblem(code, severe, kind, Users: users, Detail: detail));

        StremioManifest? manifest;
        try
        {
            // Not the provider the searches use: it goes on with the manifest it has when the
            // addon is down.
            var client = new StremioAddonClient(
                url,
                http,
                loggerFactory.CreateLogger<StremioAddonClient>()
            );
            manifest = await client.GetManifestAsync().WaitAsync(AddonTimeout).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogDebug("Status: an addon did not answer: {Error}", ex.GetType().Name);
            var detail = ex switch
            {
                TimeoutException or OperationCanceledException => "timeout",
                HttpRequestException { StatusCode: { } status } => ((int)status).ToString(),
                HttpRequestException => "unreachable",
                _ => "no-manifest",
            };
            Add("addon-down", true, detail: detail);
            return problems;
        }

        if (manifest is null)
        {
            Add("addon-down", true, detail: "no-manifest");
            return problems;
        }

        bool Has(string name) =>
            manifest.Resources.Any(r =>
                string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)
            );
        bool Searches(string type) =>
            manifest.Catalogs.Any(c =>
                c.IsSearchCapable() && string.Equals(c.Type, type, StringComparison.OrdinalIgnoreCase)
            );

        if (!Has("stream"))
            Add("addon-no-streams", true);
        if (!Has("meta"))
            Add("addon-no-meta", true);
        if (search && !Searches("movie") && !Searches("series"))
            Add("addon-no-search", true);
        else if (search && !Searches("movie"))
            Add("addon-no-search", false, "movie");
        else if (search && !Searches("series"))
            Add("addon-no-search", false, "series");

        // The addon has search, but the manifest the searches use was read while it had none.
        if (search && cache.KnownProvider(url)?.SearchInUse is { } inUse)
        {
            var movie = !inUse.Movie && Searches("movie");
            var series = !inUse.Series && Searches("series");
            if (movie || series)
                Add("search-not-back", false, movie && series ? null : movie ? "movie" : "series");
        }

        if (users is null)
        {
            var unlisted = cfg
                .Catalogs.Where(c =>
                    c.Enabled && !manifest.Catalogs.Any(m => m.Id == c.Id && m.Type == c.Type)
                )
                .Select(c => c.Name)
                .ToList();
            if (unlisted.Count > 0)
                problems.Add(new HealthProblem("catalog-unlisted", false, Catalogs: unlisted));
        }

        return problems;
    }

    /// <summary>
    /// Whether Gelato's seed file is in the folder or can be written there. The folder is not
    /// created: what is asked is whether the nearest folder that exists takes a file.
    /// </summary>
    private static bool CanSeed(string path)
    {
        try
        {
            if (File.Exists(Path.Combine(path, GelatoManager.SeedFileName)))
                return true;

            var existing = Path.GetFullPath(path);
            while (!Directory.Exists(existing))
            {
                // A file where the folder should be.
                if (File.Exists(existing))
                    return false;
                if (Path.GetDirectoryName(existing) is not { } parent)
                    return false;
                existing = parent;
            }

            using var probe = new FileStream(
                Path.Combine(existing, $".gelato-{Guid.NewGuid():N}.tmp"),
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                1,
                FileOptions.DeleteOnClose
            );
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private static string Normalize(string path) =>
        path.Trim().Replace('\\', '/').TrimEnd('/');

    private static bool SamePath(string a, string b) =>
        string.Equals(Normalize(a), Normalize(b), PathComparison);

    /// <summary>Whether the path is the library location or lies below it.</summary>
    private static bool IsIn(string path, string location) =>
        SamePath(path, location)
        || Normalize(path).StartsWith(Normalize(location) + "/", PathComparison);
}
