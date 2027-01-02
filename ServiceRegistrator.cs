using Gelato.Config;
using Gelato.Decorators;
using Gelato.Filters;
using System.Net;
using Gelato.Providers;
using Gelato.RemuxDb;
using Gelato.ScheduledTasks;
using Gelato.Services;
//using IntroDbPlugin.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Chapters;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Controller.Subtitles;
using MediaBrowser.Controller.Trickplay;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gelato;

public class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost host)
    {
        services.AddSingleton<InsertActionFilter>();
        services.AddSingleton<SearchActionFilter>();
        services.AddSingleton<PersonActionFilter>();
        services.AddSingleton<SimilarActionFilter>();
        services.AddSingleton<SuggestionsActionFilter>();
        services.AddSingleton<RemoteTitles>();
        services.AddSingleton<TmdbTitleLists>();
        services.AddSingleton<ImageResourceFilter>();
        services.AddSingleton<DeleteResourceFilter>();
        services.AddSingleton<DownloadFilter>();
        services.AddSingleton<DeadStreamFilter>();
        services.AddSingleton<StreamUserDataFilter>();
        services.AddSingleton<VersionActionFilter>();
        services.AddSingleton<HiddenListingFilter>();
        services.AddSingleton<PendingTagFilter>();
        services.AddSingleton<PendingSearchTitles>();
        services.AddSingleton<PrivateSearchTitles>();
        services.AddSingleton<ParentalRatings>();
        services.AddSingleton<MediaSegmentFilter>();
        services.AddSingleton<ShortPiecesFilter>();
        services.AddSingleton<PlaybackTimingFilter>();
        services.AddSingleton<ResumeStartFilter>();
        services.AddSingleton<SlowSubtitleFilter>();
        services.AddSingleton<LibraryStructureFilter>();
        services.AddSingleton<SyncPlayFilter>();
        services.AddSingleton<ItemEditLocks>();
        services.AddSingleton<ItemEditFilter>();
        services.AddSingleton<SyncPlaySources>();
        services.AddSingleton<ItemIdLookup>();
        services.AddSingleton<ChapterNames>();
        services.AddSingleton<ChapterPictures>();
        services.AddSingleton<FirstVersionChapters>();
        services.AddSingleton<SeriesLookupsAhead>();
        services.AddSingleton<GelatoManager>();
        services.AddSingleton<ItemWriteCounter>();
        services.AddSingleton<GelatoCache>();
        services.DecorateSingle<IItemPersistenceService, ItemPersistenceServiceDecorator>();
        services.DecorateSingle<IItemRepository, GelatoItemRepository>();
        services.AddSingleton(sp => (GelatoItemRepository)sp.GetRequiredService<IItemRepository>());
        services.DecorateSingle<IUserDataManager, UserDataManagerDecorator>();
        services.AddSingleton(sp =>
            (UserDataManagerDecorator)sp.GetRequiredService<IUserDataManager>()
        );
        services.DecorateSingle<IItemCountService, ItemCountServiceDecorator>();
        services.DecorateSingle<IMediaStreamRepository, MediaStreamRepositoryDecorator>();
        services.AddSingleton<Services.TmdbClient>();
        services.AddSingleton<GelatoStremioProviderFactory>();
        services.AddSingleton(sp => new Lazy<GelatoManager>(sp.GetRequiredService<GelatoManager>));
        services.AddSingleton<CatalogService>();
        services.AddSingleton<CatalogImportService>();
        services.AddSingleton<LibraryFolderService>();
        services.AddSingleton<Timings>();
        services.AddSingleton<PreviewFiles>();
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<PreviewFiles>());
        services.AddSingleton<KeptBytes>();
        services.AddSingleton<InstantTrickplay>();
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<InstantTrickplay>());
        services.AddSingleton<HealthService>();
        services.AddSingleton<HealthReport>();
        services.AddSingleton<PalcoCacheService>();
        services.AddSingleton<SegmentLookups>();
        services.AddSingleton<IHostedService, GelatoJavaScriptRegistrationService>();
        services.AddSingleton<IHostedService, UpgradeRepairService>();
        services.AddSingleton<IHostedService, StreamUserDataSync>();
        services.AddSingleton<IHostedService, PendingSearchTitlesRelease>();
        services.AddSingleton<IHostedService, MultiEpisodeFileWatchState>();
        services.AddSingleton<IHostedService, PreProbeNextEpisodeService>();
        services.AddSingleton<IHostedService, LegacyRowAdoptionService>();
        services.AddSingleton<IHostedService, ParkedItemAdoption>();
        services.AddSingleton<IHostedService, VersionLinkRepair>();
        services.AddSingleton<SubtitleProvider>();
        services.AddSingleton<AddonSubtitles>();
        services.AddSingleton<ISubtitleProvider>(sp => sp.GetRequiredService<SubtitleProvider>());
        services.AddSingleton(sp => new Lazy<SubtitleProvider>(
            sp.GetRequiredService<SubtitleProvider>
        ));

        // Metadata providers
        services.AddSingleton<GelatoSeriesProvider>();
        services.AddSingleton<IRemoteMetadataProvider>(sp =>
            sp.GetRequiredService<GelatoSeriesProvider>()
        );
        services.AddSingleton<GelatoMovieMetadataProvider>();
        services.AddSingleton<IRemoteMetadataProvider>(sp =>
            sp.GetRequiredService<GelatoMovieMetadataProvider>()
        );
        services.AddSingleton<GelatoEpisodeMetadataProvider>();
        services.AddSingleton<IRemoteMetadataProvider>(sp =>
            sp.GetRequiredService<GelatoEpisodeMetadataProvider>()
        );
        services.AddSingleton<GelatoSeasonMetadataProvider>();
        services.AddSingleton<IRemoteMetadataProvider>(sp =>
            sp.GetRequiredService<GelatoSeasonMetadataProvider>()
        );

        // Image provider
        services.AddSingleton<GelatoImageProvider>();
        services.AddSingleton<IRemoteImageProvider>(sp =>
            sp.GetRequiredService<GelatoImageProvider>()
        );

        // Register HttpClient for IntroDbClient
        services.AddHttpClient<IntroDbClient>(client =>
        {
            client.BaseAddress = new Uri("https://api.introdb.app");
            client.Timeout = TimeSpan.FromSeconds(IntroDbClient.DefaultTimeoutSeconds);
        });
        services.AddSingleton<IMediaSegmentProvider, IntroDbSegmentProvider>();

        services
            .AddHttpClient<RemuxDbClient>(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
                client.DefaultRequestHeaders.UserAgent.TryParseAdd(GelatoPlugin.UserAgent);
            })
            .ConfigurePrimaryHttpMessageHandler(() =>
                new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All }
            );
        // Stream links the server fetches itself: every connection is held to StreamHosts' rule.
        services
            .AddHttpClient(StreamHosts.ClientName)
            .ConfigurePrimaryHttpMessageHandler(() =>
                new SocketsHttpHandler { ConnectCallback = StreamHosts.ConnectAsync }
            );
        // The same rule. Debrid nodes shut out who opens many connections, and with that playback:
        // the previews keep to two, held open and used again.
        services
            .AddHttpClient(InstantTrickplay.ClientName)
            .SetHandlerLifetime(TimeSpan.FromMinutes(30))
            .ConfigurePrimaryHttpMessageHandler(sp =>
            {
                var previews = sp.GetRequiredService<InstantTrickplay>();
                return new SocketsHttpHandler
                {
                    MaxConnectionsPerServer = InstantTrickplay.Connections,
                    PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
                    // Ends the attempt itself: without it one goes on after its request gave up.
                    ConnectTimeout = TimeSpan.FromSeconds(3),
                    ConnectCallback = previews.ConnectAsync,
                };
            });
        services.AddSingleton<RemuxDbContributor>();
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<RemuxDbContributor>());
        services.AddSingleton<RemuxDbService>();

        services.AddHostedService<GelatoService>();
        services
            .DecorateSingle<IDtoService, DtoServiceDecorator>()
            .DecorateSingle<IMediaSourceManager, MediaSourceManagerDecorator>()
            .DecorateSingle<MediaBrowser.Controller.MediaEncoding.IMediaEncoder>(
                (_, inner) => MediaEncoderProxy.Around(inner)
            )
            .DecorateSingle<MediaBrowser.Controller.MediaEncoding.ITranscodeManager, TranscodeManagerDecorator>()
            .DecorateSingle<ISimilarItemsManager, SimilarItemsManagerDecorator>()
            .DecorateSingle<ICollectionManager, CollectionManagerDecorator>()
            .DecorateSingle<IPlaylistManager, PlaylistManagerDecorator>()
            .DecorateSingle<ISubtitleManager, SubtitleManagerDecorator>()
            .DecorateSingle<MediaBrowser.Controller.MediaEncoding.ISubtitleEncoder, SubtitleEncoderDecorator>()
            .DecorateSingle<IProviderManager, ProviderManagerDecorator>()
            .DecorateSingle<IImageProcessor, ImageProcessorDecorator>()
            .DecorateSingle<ITrickplayManager, TrickplayManagerDecorator>()
            .DecorateSingle<IChapterManager, ChapterManagerDecorator>();
        // Expose the concrete decorator as Lazy so ImageProcessorDecorator can call SaveImageDirect
        // without introducing a circular dependency at construction time.
        services.AddSingleton(sp => new Lazy<ProviderManagerDecorator>(
            () => (ProviderManagerDecorator)sp.GetRequiredService<IProviderManager>()));
        services.AddSingleton(sp => new Lazy<ILibraryManager>(
            sp.GetRequiredService<ILibraryManager>));
        services.AddSingleton(sp => new Lazy<IMediaSourceManager>(
            sp.GetRequiredService<IMediaSourceManager>));
        services.AddSingleton(sp => new Lazy<IProviderManager>(
            sp.GetRequiredService<IProviderManager>));
        services.AddSingleton(sp => new Lazy<ISubtitleManager>(
            sp.GetRequiredService<ISubtitleManager>
        ));
        // Lazy: MediaSegmentManager takes the segment providers, whose IntroDB one uses SegmentLookups.
        services.AddSingleton(sp => new Lazy<IMediaSegmentManager>(
            sp.GetRequiredService<IMediaSegmentManager>
        ));
        // Lazy: SessionManager depends on IMediaSourceManager, whose decorator uses SyncPlaySources.
        services.AddSingleton(sp => new Lazy<ISessionManager>(
            sp.GetRequiredService<ISessionManager>
        ));

        services.PostConfigure<Microsoft.AspNetCore.Mvc.MvcOptions>(o =>
        {
            o.Filters.AddService<PlaybackTimingFilter>(order: -1);
            o.Filters.AddService<InsertActionFilter>(order: 1);
            o.Filters.AddService<SearchActionFilter>(order: 2);
            o.Filters.AddService<PersonActionFilter>(order: 2);
            o.Filters.AddService<SimilarActionFilter>(order: 2);
            o.Filters.AddService<SuggestionsActionFilter>(order: 2);
            o.Filters.AddService<ImageResourceFilter>();
            o.Filters.AddService<DeleteResourceFilter>();
            // After InsertActionFilter: a search result's download names the result, which that
            // one puts into the library first, and it keeps the media source the request names.
            o.Filters.AddService<DownloadFilter>(order: 2);
            o.Filters.AddService<DeadStreamFilter>();
            o.Filters.AddService<StreamUserDataFilter>();
            o.Filters.AddService<VersionActionFilter>();
            o.Filters.AddService<HiddenListingFilter>();
            o.Filters.AddService<PendingTagFilter>();
            o.Filters.AddService<MediaSegmentFilter>();
            o.Filters.AddService<ShortPiecesFilter>();
            o.Filters.AddService<ResumeStartFilter>();
            o.Filters.AddService<SlowSubtitleFilter>();
            o.Filters.AddService<LibraryStructureFilter>();
            o.Filters.AddService<SyncPlayFilter>();
            o.Filters.AddService<ItemEditFilter>();
        });
    }

    public class GelatoService(IConfiguration config, ILogger<GelatoService> log) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            ApplyFFmpeg(GelatoPlugin.Instance?.Configuration);
            // Jellyfin reads both values on every probe, so a saved change takes effect at once.
            GelatoPlugin.ConfigurationChanged += ApplyFFmpeg;
            return Task.CompletedTask;
        }

        private void ApplyFFmpeg(PluginConfiguration? cfg)
        {
            var analyze = cfg?.FFmpegAnalyzeDuration ?? "5M";
            var probe = cfg?.FFmpegProbeSize ?? "40M";
            if (config["FFmpeg:probesize"] == probe && config["FFmpeg:analyzeduration"] == analyze)
                return;

            config["FFmpeg:probesize"] = probe;
            config["FFmpeg:analyzeduration"] = analyze;

            log.LogInformation(
                "Gelato: set FFmpeg:probesize={Probe}, FFmpeg:analyzeduration={Analyze}",
                probe,
                analyze
            );
        }

        /// <summary>
        /// Leaves the seeded Gelato library folders empty on shutdown so an upgrade to
        /// Jellyfin 12 cannot destroy the library.
        /// </summary>
        /// <remarks>
        /// Jellyfin 12's MigrateLinkedChildren migration deletes every non-folder item whose
        /// path does not sit under a library location. Gelato's items are addressed by
        /// gelato:// and https:// URLs, so all of them qualify and are removed on the first
        /// Jellyfin 12 start. That cleanup is skipped entirely when any library location is
        /// missing or empty, and the only file Gelato puts in its folders is the seed stub —
        /// so removing it here disarms the migration. GelatoManager.SeedFolder recreates the
        /// stub on the next start, so a normal restart is unaffected.
        ///
        /// Every seeded folder is covered, per-user overrides included, and only a stub with
        /// Gelato's own content is removed: a "stub.txt" someone else put in a shared folder is
        /// not ours to delete.
        /// </remarks>
        public Task StopAsync(CancellationToken cancellationToken)
        {
            GelatoPlugin.ConfigurationChanged -= ApplyFFmpeg;
            var cfg = GelatoPlugin.Instance?.Configuration;
            if (cfg is null)
                return Task.CompletedTask;

            foreach (var folder in cfg.GetLibraryPaths())
            {
                try
                {
                    GelatoManager.RemoveSeedFile(folder.Path, log);
                }
                catch (Exception ex)
                {
                    // Never block shutdown over this.
                    log.LogWarning(
                        ex,
                        "Gelato: could not remove the seed file in {Path}; a Jellyfin 12 upgrade may prune Gelato items.",
                        folder.Path
                    );
                }
            }

            return Task.CompletedTask;
        }
    }
}

public static class ServiceCollectionDecorationExtensions
{
    private static object BuildInner(IServiceProvider sp, ServiceDescriptor d)
    {
        if (d.ImplementationInstance is not null)
            return d.ImplementationInstance;
        if (d.ImplementationFactory is not null)
            return d.ImplementationFactory(sp);
        return ActivatorUtilities.CreateInstance(sp, d.ImplementationType!);
    }

    public static IServiceCollection DecorateSingle<TService, TDecorator>(
        this IServiceCollection services
    )
        where TDecorator : class, TService =>
        services.DecorateSingle<TService>(
            (sp, inner) => ActivatorUtilities.CreateInstance<TDecorator>(sp, inner)
        );

    public static IServiceCollection DecorateSingle<TService>(
        this IServiceCollection services,
        Func<IServiceProvider, TService, TService> decorate
    )
        where TService : notnull
    {
        var original = services.LastOrDefault(sd => sd.ServiceType == typeof(TService));
        if (original is null)
            return services; // nothing to decorate

        services.Remove(original);

        services.Add(
            new ServiceDescriptor(
                typeof(TService),
                sp =>
                {
                    var inner = (TService)BuildInner(sp, original);
                    return decorate(sp, inner);
                },
                original.Lifetime
            )
        );

        return services;
    }
}
