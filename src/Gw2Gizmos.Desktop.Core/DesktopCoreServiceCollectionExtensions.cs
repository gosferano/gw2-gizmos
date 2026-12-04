using Gw2Gizmos.Data.Worker;
using Gw2Gizmos.Data.Worker.Configuration;
using Gw2Gizmos.Data.Worker.Notifications;
using Gw2Gizmos.Data.Worker.Updaters;
using Gw2Gizmos.Desktop.Core.Navigation;
using Gw2Gizmos.MumbleLink.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gw2Gizmos.Desktop.Core;

public static class DesktopCoreServiceCollectionExtensions
{
    /// <summary>
    /// Registers everything the desktop shares across UI heads: the per-user stores, the update check, the
    /// worker-config pipe host and worker launcher, event reminders, the log viewer's feed, the account/session readers and selection services,
    /// every view-model, and the in-process trading-post delivery poller.
    /// <para>
    /// The calling head must also register its implementations of the seams: <c>IUiDispatcher</c>,
    /// <c>IItemsViewFactory</c>, <c>IDialogService</c>, <c>IClipboardService</c>, <c>INavigationService</c>,
    /// <c>IToastService</c>, <c>IStartupRegistration</c> and <c>ISecretProtector</c>, plus the database provider
    /// (e.g. <c>AddGw2GizmosSqlite</c>) matching <see cref="DesktopDatabaseSettings.Provider"/>.
    /// </para>
    /// </summary>
    /// <param name="logStore">The log viewer's buffer, created before the host because the logger writes to it.</param>
    /// <param name="workerConfigPipeName">The pipe the worker process fetches its live config from.</param>
    /// <param name="mumbleLinkFilePath">Where the head's MumbleLink bridge mirrors the game's shared memory (Linux);
    /// null when the worker can read the game's shared memory itself (Windows).</param>
    public static IServiceCollection AddGw2GizmosDesktopCore(
        this IServiceCollection services,
        AppPaths paths,
        LogStore logStore,
        string workerConfigPipeName,
        DesktopDatabaseSettings database,
        string? mumbleLinkFilePath = null
    )
    {
        // The desktop owns its own state as per-user files (the worker owns the ingestion DB and the desktop
        // opens it read-only). These are registered before the engine so its TryAdd defaults are skipped.
        services.AddSingleton(paths);
        // Self-update: the periodic Velopack check (also asked whether this is an installed build) records a staged
        // update in UpdateStatus, which the dashboard's App card reads.
        services.AddSingleton<UpdateStatus>();
        services.AddSingleton<AppUpdateService>();
        services.AddHostedService(sp => sp.GetRequiredService<AppUpdateService>());
        // Per-sync trigger generations: bumped when the user enables a feature or adds a key, so the worker syncs
        // that data immediately. Registered first — the key/feature stores bump it.
        services.AddSingleton<SyncTriggerStore>();
        // Queues user "delete stored data" requests; shipped to the worker (sole DB writer) over the config pipe.
        services.AddSingleton<DeleteRequestStore>();
        // Hides sessions/segments the user deleted this run until the worker processes the delete (avoids a reappear).
        services.AddSingleton<SessionDeletionTracker>();
        services.AddSingleton<FileGw2ApiKeyStore>();
        services.AddSingleton<IGw2ApiKeyProvider>(sp => sp.GetRequiredService<FileGw2ApiKeyStore>());
        // Shared validate-and-store path for the API Keys page and first-run onboarding.
        services.AddSingleton<ApiKeyRegistrar>();
        services.AddSingleton<OnboardingStore>();
        // Worker config the desktop owns (source of truth, persisted here) and pushes to the worker over the
        // config pipe: feature on/off toggles, per-sync intervals, and the trigger generations.
        services.AddSingleton<FeatureSettingsStore>();
        services.AddSingleton<IntervalSettingsStore>();
        // Serve keys + features + intervals to the cross-platform worker over a local pipe (it never reads our
        // secret file).
        services.AddHostedService(sp => new WorkerConfigHost(
            workerConfigPipeName,
            sp.GetRequiredService<FileGw2ApiKeyStore>(),
            sp.GetRequiredService<FeatureSettingsStore>(),
            sp.GetRequiredService<IntervalSettingsStore>(),
            sp.GetRequiredService<SyncTriggerStore>(),
            sp.GetRequiredService<DeleteRequestStore>(),
            sp.GetRequiredService<ILogger<WorkerConfigHost>>()
        ));
        // Spawns the worker with the same database and this pipe's name; the head starts it once the host is up.
        services.AddSingleton(sp => new WorkerProcessLauncher(
            paths,
            database,
            workerConfigPipeName,
            sp.GetRequiredService<ILogger<WorkerProcessLauncher>>(),
            mumbleLinkFilePath
        ));
        // Starts the worker and restarts it if it dies; each UI head calls Start at startup and Stop at exit.
        services.AddSingleton<WorkerSupervisor>();
        // What the game is doing right now, read straight from MumbleLink (the bridge's file on Linux, the game's
        // shared memory on Windows) for the Dashboard's live session card; plus map names for it.
        services.AddSingleton<MapGeometry>();
        services.AddSingleton(provider => new LiveGameMonitor(
            mumbleLinkFilePath is not null ? MumbleLinkReader.CreateForFile(mumbleLinkFilePath)
            : OperatingSystem.IsWindows() ? MumbleLinkReader.Create()
            : null,
            provider.GetRequiredService<MapGeometry>()));
        services.AddSingleton<MapNames>();
        // The in-process delivery poller persists its baseline to a file rather than the worker-owned DB.
        services.AddSingleton<IDeliveryBaselineStore, FileDeliveryBaselineStore>();

        // Notifications surface only as OS notifications (no in-app feed). A per-category global toggle on the
        // Notifications page can silence a category; the dispatcher checks it before firing.
        services.AddSingleton<NotificationSettingsStore>();
        services.AddSingleton<INotifier, NotificationDispatcher>();

        // Event reminders + Events-screen state: the per-event opt-in store, the favorites (pin-to-top) store,
        // the configurable lead-time setting, and the scheduler that notifies before a subscribed event begins.
        services.AddSingleton<EventSubscriptionStore>();
        services.AddSingleton<EventFavoritesStore>();
        services.AddSingleton<ReminderSettingsStore>();
        services.AddHostedService<EventReminderService>();
        // The day-night cycle (Events page and Dashboard); a singleton so its clock keeps ticking.
        services.AddSingleton<DayNightSettingsStore>();
        services.AddSingleton<DayNightViewModel>();

        // The user's price alerts on trading-post items.
        services.AddSingleton<PriceAlertStore>();
        services.AddHostedService<PriceAlertService>();
        services.AddSingleton<PriceAlertEditing>();

        // Notifies when one of the selected account's trading-post orders gets undercut or outbid.
        services.AddHostedService<TradingPostAlertService>();

        // In-app log viewer: this process's events (the head's logger writes to logStore) + the worker's (tailed file).
        services.AddSingleton(logStore);
        services.AddHostedService<WorkerLogTailer>();

        // View-models (each head registers the pages/views that render them).
        // Lets open pages refresh in place when the worker writes what they show.
        services.AddSingleton<DataChangeMonitor>();
        services.AddTransient<DashboardViewModel>();
        services.AddSingleton<NotificationsViewModel>();
        // Singleton so its one-second countdown clock keeps ticking and the event list is built once.
        services.AddSingleton<EventsViewModel>();
        // Singleton so the map stays where it was left between visits.
        services.AddSingleton<WorldMapViewModel>();
        services.AddSingleton<MapLandmarkProvider>();
        // Singleton so the map stays where it was left between visits; the provider remembers the account's team.
        services.AddSingleton<WvwViewModel>();
        services.AddSingleton<WvwMatchupProvider>();
        services.AddSingleton<WvwSettingsStore>();
        services.AddSingleton<CraftFromStockSettingsStore>();
        services.AddSingleton<InventoryCleanupSettingsStore>();
        services.AddSingleton<GoalStore>();
        services.AddSingleton<LogsViewModel>();
        // Transient so the page re-reads the stored keys (and current feature state) on every navigation.
        services.AddTransient<ApiKeysViewModel>();
        // Transient so the page reflects the current toggle/permission state on every navigation.
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<StoredDataViewModel>();
        services.AddTransient<AdvancedSettingsViewModel>();
        services.AddTransient<OnboardingViewModel>();
        // Transient so the grid re-reads the worker's latest item/market data on every navigation.
        services.AddTransient<ItemsViewModel>();
        // Account: a shared read-only reader; each VM is transient so a section reloads fresh on navigation.
        services.AddSingleton<AccountReader>();
        services.AddSingleton<AchievementsReader>();
        services.AddSingleton<ResetProgressReader>();
        // Whether the worker has migrated the database yet, for readers that start before it has.
        services.AddSingleton<DatabaseSchema>();
        services.AddSingleton<CompletedEvents>();
        // Carries the drilled-into account across parameterless page navigation.
        services.AddSingleton<SelectedAccountService>();
        services.AddTransient<AccountViewModel>();
        services.AddTransient<AccountValueViewModel>();
        services.AddTransient<WalletViewModel>();
        services.AddTransient<MaterialStorageViewModel>();
        services.AddTransient<BankViewModel>();
        services.AddTransient<SharedInventoryViewModel>();
        // Characters: the drilled-into character (transient nav context), the hub + per-character VMs.
        services.AddSingleton<SelectedCharacterService>();
        // What the Items / Events pages open on when navigated to from elsewhere (the global search).
        services.AddSingleton<PageTargets>();
        services.AddSingleton<NavigationHistory>();
        // Item rarities, for colouring item names and icons like the game does.
        services.AddSingleton<ItemRarities>();
        // Which items the Items page lists, so their names elsewhere link to it.
        services.AddSingleton<ItemLinks>();
        // Item prices for item hover text, looked up when it opens.
        services.AddSingleton<ItemPrices>();
        // The global search (Ctrl+K): one overlay for the app's lifetime.
        services.AddSingleton<GlobalSearch>();
        services.AddSingleton<GlobalSearchViewModel>();
        services.AddTransient<CharactersViewModel>();
        services.AddTransient<AchievementsViewModel>();
        services.AddTransient<ResetProgressViewModel>();
        services.AddTransient<ResetProgressCardViewModel>();
        services.AddTransient<CharacterViewModel>();
        services.AddTransient<CharacterInventoryViewModel>();
        // Sessions: the drilled-into session/segment (transient nav context), the hub + per-session/segment VMs.
        services.AddSingleton<SelectedSessionService>();
        services.AddTransient<SessionsViewModel>();
        services.AddTransient<TradingPostViewModel>();
        services.AddTransient<TradingPostOrdersViewModel>();
        services.AddTransient<TradingPostHistoryViewModel>();
        services.AddTransient<TradingPostProfitViewModel>();
        services.AddTransient<AdvisorViewModel>();
        services.AddTransient<GoalsViewModel>();
        services.AddTransient<CraftFromStockViewModel>();
        services.AddTransient<InventoryCleanupViewModel>();
        services.AddTransient<PriceAlertsViewModel>();
        services.AddTransient<SessionViewModel>();
        services.AddTransient<SessionLootViewModel>();

        // Only the lightweight delivery poller runs in the UI process; ingestion is the worker's job. Last, so the
        // desktop's registrations above take precedence over the engine's TryAdd defaults.
        services.AddGw2GizmosDeliveryNotifications(database.DesktopConnectionString);

        return services;
    }
}
