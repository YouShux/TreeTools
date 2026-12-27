using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using Dalamud.Plugin;
using OmenTools;

namespace TreeTools.Dalamud;

/// <summary>集中缓存 Dalamud 内部插件、配置文件、仓库及全局配置反射元数据，避免跨模块重复反射。</summary>
public sealed class DalamudPluginInternals
{
    public const BindingFlags INSTANCE_FLAGS = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    public const BindingFlags STATIC_FLAGS   = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly Lock                                                      InitLock                = new();
    private static readonly ConcurrentDictionary<string, Func<object?>?>              ServiceGetters          = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<Type, PropertyInfo?>                 ExposedManifestProps    = new();
    private static readonly ConcurrentDictionary<Type, PropertyInfo?>                 InstalledFromURLProps   = new();
    private static readonly ConcurrentDictionary<Type, MultiMonitorViewportAccessor?> ViewportAccessors       = new();
    private static          DalamudPluginInternals?                                   cachedInstance;

    private DalamudPluginInternals
    (
        object           pluginManager,
        object           profileManager,
        Type             pluginManagerType,
        Type             profileManagerType,
        Type             profileType,
        Type             localPluginType,
        Type             localManifestType,
        Type             remoteManifestType,
        Type             repositoryType,
        Type?            availableUpdateType,
        Type             loadReasonType,
        Type             disposalModeType,
        PropertyInfo     installedPluginsProperty,
        MethodInfo       applyAllWantStatesMethod,
        PropertyInfo     defaultProfileProperty,
        PropertyInfo     profilesProperty,
        MethodInfo       profileAddOrUpdateMethod,
        object           installerLoadReason,
        object           waitBeforeDisposeMode
    )
    {
        PluginManager            = pluginManager;
        ProfileManager           = profileManager;
        PluginManagerType        = pluginManagerType;
        ProfileManagerType       = profileManagerType;
        ProfileType              = profileType;
        LocalPluginType          = localPluginType;
        LocalManifestType        = localManifestType;
        RemoteManifestType       = remoteManifestType;
        RepositoryType           = repositoryType;
        AvailableUpdateType      = availableUpdateType;
        LoadReasonType           = loadReasonType;
        DisposalModeType         = disposalModeType;
        InstalledPluginsProperty = installedPluginsProperty;
        ApplyAllWantStatesMethod = applyAllWantStatesMethod;
        DefaultProfileProperty   = defaultProfileProperty;
        ProfilesProperty         = profilesProperty;
        ProfileAddOrUpdateMethod = profileAddOrUpdateMethod;
        InstallerLoadReason      = installerLoadReason;
        WaitBeforeDisposeMode    = waitBeforeDisposeMode;

        AvailablePluginsProperty  = pluginManagerType.GetProperty("AvailablePlugins", INSTANCE_FLAGS);
        PluginsReadyProperty      = pluginManagerType.GetProperty("PluginsReady", INSTANCE_FLAGS);
        InstalledPluginsListField = pluginManagerType.GetField("installedPluginsList", INSTANCE_FLAGS)
            ?? pluginManagerType.GetField("installedPlugins", INSTANCE_FLAGS);
        PluginListLockField       = pluginManagerType.GetField("pluginListLock", INSTANCE_FLAGS);
        HappyHTTPClientField      = pluginManagerType.GetField("happyHttpClient", INSTANCE_FLAGS);
        ReposProperty             = pluginManagerType.GetProperty("Repos", INSTANCE_FLAGS);
        DalamudAPILevelProperty   = pluginManagerType.GetProperty("DalamudApiLevel", BindingFlags.Static | BindingFlags.Public);

        SetPluginReposMethod = pluginManagerType.GetMethod(
            "SetPluginReposFromConfigAsync", INSTANCE_FLAGS, null, [typeof(bool)], null);
        ReloadRepoMethod = pluginManagerType.GetMethod(
            "ReloadRepoAsync", INSTANCE_FLAGS, null, [repositoryType], null);
        WaitForReposMethod = pluginManagerType.GetMethod(
            "WaitForReposAsync", INSTANCE_FLAGS, null, Type.EmptyTypes, null);
        DownloadPluginMethod = pluginManagerType.GetMethod(
            "DownloadPluginAsync", INSTANCE_FLAGS, null, [remoteManifestType, typeof(bool)], null);
        InstallPluginMethod = pluginManagerType.GetMethod(
            "InstallPluginAsync", INSTANCE_FLAGS, null, [remoteManifestType, typeof(bool), loadReasonType], null);
        InstallPluginInternalMethod = pluginManagerType.GetMethod(
            "InstallPluginInternalAsync", INSTANCE_FLAGS, null,
            [remoteManifestType, typeof(bool), loadReasonType, typeof(Stream), localPluginType], null);
        RemovePluginMethod = pluginManagerType.GetMethod("RemovePlugin", INSTANCE_FLAGS, null, [localPluginType], null)
            ?? pluginManagerType.GetMethod("RemovePluginAsync", INSTANCE_FLAGS, null, [localPluginType], null);
        NotifyInstalledPluginsChangedMethod = pluginManagerType.GetMethod(
            "NotifyInstalledPluginsChanged", INSTANCE_FLAGS, null, Type.EmptyTypes, null);
        NotifyAvailablePluginsChangedMethod = pluginManagerType.GetMethod(
            "NotifyAvailablePluginsChanged", INSTANCE_FLAGS, null, Type.EmptyTypes, null);
        UseTestingMethod = pluginManagerType.GetMethod("UseTesting", INSTANCE_FLAGS, [remoteManifestType]);
        IsManifestEligibleMethod = pluginManagerType.GetMethod("IsManifestEligible", INSTANCE_FLAGS, [remoteManifestType]);
        if (availableUpdateType is not null)
        {
            AvailablePluginUpdateCtor = availableUpdateType.GetConstructor(
                INSTANCE_FLAGS, null, [localPluginType, remoteManifestType, typeof(bool)], null);
            UpdateSinglePluginMethod = pluginManagerType.GetMethod(
                "UpdateSinglePluginAsync", INSTANCE_FLAGS, null, [availableUpdateType, typeof(bool), typeof(bool)], null);
        }

        RepoMasterURLProperty    = repositoryType.GetProperty("PluginMasterUrl", INSTANCE_FLAGS);
        RepoIsEnabledProperty    = repositoryType.GetProperty("IsEnabled", INSTANCE_FLAGS);
        RepoIsThirdPartyProperty = repositoryType.GetProperty("IsThirdParty", INSTANCE_FLAGS);
        RepoStateProperty        = repositoryType.GetProperty("State", INSTANCE_FLAGS);
        RepoPluginMasterProperty = repositoryType.GetProperty("PluginMaster", INSTANCE_FLAGS);

        RemoteInternalNameProperty        = remoteManifestType.GetProperty("InternalName", INSTANCE_FLAGS);
        RemoteNameProperty                = remoteManifestType.GetProperty("Name", INSTANCE_FLAGS);
        RemoteAuthorProperty              = remoteManifestType.GetProperty("Author", INSTANCE_FLAGS);
        RemoteAssemblyVersionProperty     = remoteManifestType.GetProperty("AssemblyVersion", INSTANCE_FLAGS);
        RemoteDownloadLinkInstallProperty = remoteManifestType.GetProperty("DownloadLinkInstall", INSTANCE_FLAGS);
        RemoteDownloadLinkUpdateProperty  = remoteManifestType.GetProperty("DownloadLinkUpdate", INSTANCE_FLAGS);
        RemoteRepoURLProperty             = remoteManifestType.GetProperty("RepoUrl", INSTANCE_FLAGS);
        RemoteSourceRepoProperty          = remoteManifestType.GetProperty("SourceRepo", INSTANCE_FLAGS);

        ProfileManagerIsBusyProperty       = profileManagerType.GetProperty("IsBusy", INSTANCE_FLAGS);
        AddNewProfileMethod                = profileManagerType.GetMethod("AddNewProfile", INSTANCE_FLAGS);
        DeleteProfileAsyncMethod           = profileManagerType.GetMethod("DeleteProfileAsync", INSTANCE_FLAGS);
        ProfileManagerConfigField          = profileManagerType.GetField("config", INSTANCE_FLAGS);
        ProfileConfigQueueSaveMethod       = ProfileManagerConfigField?.FieldType.GetMethod("QueueSave", INSTANCE_FLAGS);
        ProfileConfigSavedProfilesProperty = ProfileManagerConfigField?.FieldType.GetProperty("SavedProfiles", INSTANCE_FLAGS);

        ProfileGUIDProperty      = profileType.GetProperty("Guid", INSTANCE_FLAGS);
        ProfileNameProperty      = profileType.GetProperty("Name", INSTANCE_FLAGS);
        ProfileIsDefaultProperty = profileType.GetProperty("IsDefaultProfile", INSTANCE_FLAGS);
        ProfileIsEnabledProperty = profileType.GetProperty("IsEnabled", INSTANCE_FLAGS);
        ProfilePluginsProperty   = profileType.GetProperty("Plugins", INSTANCE_FLAGS);

        var profileModelType = pluginManagerType.Assembly.GetType("Dalamud.Plugin.Internal.Profiles.ProfileModel");
        ProfileModelGUIDProperty = profileModelType?.GetProperty("Guid", INSTANCE_FLAGS);
        var pluginEntryType = ProfilePluginsProperty?.PropertyType.GetGenericArguments() is { Length: > 0 } arguments
            ? arguments[0]
            : null;
        ProfilePluginInternalNameProperty = pluginEntryType?.GetProperty("InternalName", INSTANCE_FLAGS);

        ProfileWantsPluginMethod = profileType.GetMethod(
            "WantsPlugin", INSTANCE_FLAGS, null, [typeof(Guid)], null);
        ProfileCheckWantsActiveMethod = profileType.GetMethod(
            "CheckWantsActiveFromGameState", INSTANCE_FLAGS, null, [typeof(ulong)], null);
        ProfileClearEphemeralOverrideMethod = profileType.GetMethod(
            "ClearEphemeralOverride", INSTANCE_FLAGS, null, [typeof(Guid)], null);
        ProfileRemoveMethod = profileType.GetMethod(
                "RemoveAsync", INSTANCE_FLAGS, null, [typeof(Guid), typeof(bool), typeof(bool)], null)
            ?? profileType.GetMethod(
                "RemovePluginAsync", INSTANCE_FLAGS, null, [typeof(Guid), typeof(bool), typeof(bool)], null);
        ProfileSetStateAsyncMethod = profileType.GetMethod(
            "SetStateAsync", INSTANCE_FLAGS, null, [typeof(bool), typeof(bool)], null);

        LocalInternalNameProperty       = localPluginType.GetProperty("InternalName", INSTANCE_FLAGS);
        LocalNameProperty               = localPluginType.GetProperty("Name", INSTANCE_FLAGS);
        LocalDLLFileProperty            = localPluginType.GetProperty("DllFile", INSTANCE_FLAGS);
        LocalStateProperty              = localPluginType.GetProperty("State", INSTANCE_FLAGS);
        LocalIsLoadedProperty           = localPluginType.GetProperty("IsLoaded", INSTANCE_FLAGS);
        LocalIsDevProperty              = localPluginType.GetProperty("IsDev", INSTANCE_FLAGS);
        LocalHasEverStartedLoadProperty = localPluginType.GetProperty("HasEverStartedLoad", INSTANCE_FLAGS);
        LocalIsBannedProperty           = localPluginType.GetProperty("IsBanned", INSTANCE_FLAGS);
        LocalIsDecommissionedProperty   = localPluginType.GetProperty("IsDecommissioned", INSTANCE_FLAGS);
        LocalWorkingIDProperty          = localPluginType.GetProperty("EffectiveWorkingPluginId", INSTANCE_FLAGS);
        LocalEffectiveVersionProperty   = localPluginType.GetProperty("EffectiveVersion", INSTANCE_FLAGS);
        LocalManifestProperty           = localPluginType.GetProperty("Manifest", INSTANCE_FLAGS);
        LocalDalamudInterfaceProperty   = localPluginType.GetProperty("DalamudInterface", INSTANCE_FLAGS);
        LocalInstanceField              = localPluginType.GetField("instance", INSTANCE_FLAGS);
        LocalLoadMethod = localPluginType.GetMethod(
            "LoadAsync", INSTANCE_FLAGS, null, [loadReasonType, typeof(bool), typeof(CancellationToken)], null);
        LocalUnloadMethod = localPluginType.GetMethod(
            "UnloadAsync", INSTANCE_FLAGS, null, [disposalModeType], null);
        LocalReloadMethod = localPluginType.GetMethod(
            "ReloadAsync", INSTANCE_FLAGS, null, [disposalModeType], null);
        LocalDisposeAsyncMethod = localPluginType.GetMethod(
            "DisposeAsync", INSTANCE_FLAGS, null, Type.EmptyTypes, null);

        ManifestAuthorProperty               = localManifestType.GetProperty("Author", INSTANCE_FLAGS);
        ManifestScheduledForDeletionProperty = localManifestType.GetProperty("ScheduledForDeletion", INSTANCE_FLAGS);
        ManifestInstalledFromURLProperty     = localManifestType.GetProperty("InstalledFromUrl", INSTANCE_FLAGS);
        ManifestWorkingPluginIDProperty      = localManifestType.GetProperty("WorkingPluginId", INSTANCE_FLAGS);
    }

    public object           PluginManager                       { get; }
    public object           ProfileManager                      { get; }
    public Type             PluginManagerType                   { get; }
    public Type             ProfileManagerType                  { get; }
    public Type             ProfileType                         { get; }
    public Type             LocalPluginType                     { get; }
    public Type             LocalManifestType                   { get; }
    public Type             RemoteManifestType                  { get; }
    public Type             RepositoryType                      { get; }
    public Type?            AvailableUpdateType                 { get; }
    public Type             LoadReasonType                      { get; }
    public Type             DisposalModeType                    { get; }
    public PropertyInfo     InstalledPluginsProperty            { get; }
    public PropertyInfo?    AvailablePluginsProperty            { get; }
    public PropertyInfo?    PluginsReadyProperty                { get; }
    public FieldInfo?       InstalledPluginsListField           { get; }
    public FieldInfo?       PluginListLockField                 { get; }
    public FieldInfo?       HappyHTTPClientField                { get; }
    public PropertyInfo?    ReposProperty                       { get; }
    public PropertyInfo?    DalamudAPILevelProperty             { get; }
    public MethodInfo?      SetPluginReposMethod                { get; }
    public MethodInfo?      ReloadRepoMethod                    { get; }
    public MethodInfo?      WaitForReposMethod                  { get; }
    public MethodInfo?      DownloadPluginMethod                { get; }
    public MethodInfo?      InstallPluginMethod                 { get; }
    public MethodInfo?      InstallPluginInternalMethod         { get; }
    public MethodInfo?      UpdateSinglePluginMethod            { get; }
    public MethodInfo?      RemovePluginMethod                  { get; }
    public MethodInfo?      NotifyInstalledPluginsChangedMethod { get; }
    public MethodInfo?      NotifyAvailablePluginsChangedMethod { get; }
    public MethodInfo?      UseTestingMethod                    { get; }
    public MethodInfo?      IsManifestEligibleMethod            { get; }
    public ConstructorInfo? AvailablePluginUpdateCtor           { get; }
    public PropertyInfo?    RepoMasterURLProperty               { get; }
    public PropertyInfo?    RepoIsEnabledProperty               { get; }
    public PropertyInfo?    RepoIsThirdPartyProperty            { get; }
    public PropertyInfo?    RepoStateProperty                   { get; }
    public PropertyInfo?    RepoPluginMasterProperty            { get; }
    public PropertyInfo?    RemoteInternalNameProperty          { get; }
    public PropertyInfo?    RemoteNameProperty                  { get; }
    public PropertyInfo?    RemoteAuthorProperty                { get; }
    public PropertyInfo?    RemoteAssemblyVersionProperty       { get; }
    public PropertyInfo?    RemoteDownloadLinkInstallProperty   { get; }
    public PropertyInfo?    RemoteDownloadLinkUpdateProperty    { get; }
    public PropertyInfo?    RemoteRepoURLProperty               { get; }
    public PropertyInfo?    RemoteSourceRepoProperty            { get; }
    public PropertyInfo     DefaultProfileProperty              { get; }
    public PropertyInfo     ProfilesProperty                    { get; }
    public PropertyInfo?    ProfileManagerIsBusyProperty        { get; }
    public MethodInfo       ApplyAllWantStatesMethod            { get; }
    public MethodInfo?      AddNewProfileMethod                 { get; }
    public MethodInfo?      DeleteProfileAsyncMethod            { get; }
    public FieldInfo?       ProfileManagerConfigField           { get; }
    public MethodInfo?      ProfileConfigQueueSaveMethod        { get; }
    public PropertyInfo?    ProfileConfigSavedProfilesProperty  { get; }
    public PropertyInfo?    ProfileGUIDProperty                 { get; }
    public PropertyInfo?    ProfileNameProperty                 { get; }
    public PropertyInfo?    ProfileIsDefaultProperty            { get; }
    public PropertyInfo?    ProfileIsEnabledProperty            { get; }
    public PropertyInfo?    ProfilePluginsProperty              { get; }
    public PropertyInfo?    ProfilePluginInternalNameProperty   { get; }
    public PropertyInfo?    ProfileModelGUIDProperty            { get; }
    public MethodInfo?      ProfileWantsPluginMethod            { get; }
    public MethodInfo?      ProfileCheckWantsActiveMethod       { get; }
    public MethodInfo?      ProfileClearEphemeralOverrideMethod { get; }
    public MethodInfo       ProfileAddOrUpdateMethod            { get; }
    public MethodInfo?      ProfileRemoveMethod                 { get; }
    public MethodInfo?      ProfileSetStateAsyncMethod          { get; }
    public PropertyInfo?    LocalInternalNameProperty           { get; }
    public PropertyInfo?    LocalNameProperty                   { get; }
    public PropertyInfo?    LocalDLLFileProperty                { get; }
    public PropertyInfo?    LocalStateProperty                  { get; }
    public PropertyInfo?    LocalIsLoadedProperty               { get; }
    public PropertyInfo?    LocalIsDevProperty                  { get; }
    public PropertyInfo?    LocalHasEverStartedLoadProperty     { get; }
    public PropertyInfo?    LocalIsBannedProperty               { get; }
    public PropertyInfo?    LocalIsDecommissionedProperty       { get; }
    public PropertyInfo?    LocalWorkingIDProperty              { get; }
    public PropertyInfo?    LocalEffectiveVersionProperty       { get; }
    public PropertyInfo?    LocalManifestProperty               { get; }
    public PropertyInfo?    LocalDalamudInterfaceProperty       { get; }
    public FieldInfo?       LocalInstanceField                  { get; }
    public MethodInfo?      LocalLoadMethod                     { get; }
    public MethodInfo?      LocalUnloadMethod                   { get; }
    public MethodInfo?      LocalReloadMethod                   { get; }
    public MethodInfo?      LocalDisposeAsyncMethod             { get; }
    public PropertyInfo?    ManifestAuthorProperty              { get; }
    public PropertyInfo?    ManifestScheduledForDeletionProperty { get; }
    public PropertyInfo?    ManifestInstalledFromURLProperty    { get; }
    public PropertyInfo?    ManifestWorkingPluginIDProperty     { get; }
    public object           InstallerLoadReason                 { get; }
    public object           WaitBeforeDisposeMode               { get; }

    public static bool TryGet
    (
        [NotNullWhen(true)] out DalamudPluginInternals? internals,
        out string?                                     error
    )
    {
        error = null;
        if (cachedInstance is { } existing)
        {
            internals = existing;
            return true;
        }

        lock (InitLock)
        {
            if (cachedInstance is { } initialized)
            {
                internals = initialized;
                return true;
            }

            try
            {
                var dal = typeof(IDalamudPluginInterface).Assembly;
                var pluginManagerType = dal.GetType("Dalamud.Plugin.Internal.PluginManager", true)!;
                var profileManagerType = dal.GetType("Dalamud.Plugin.Internal.Profiles.ProfileManager", true)!;
                var profileType = dal.GetType("Dalamud.Plugin.Internal.Profiles.Profile", true)!;
                var localPluginType = dal.GetType("Dalamud.Plugin.Internal.Types.LocalPlugin", true)!;
                var localManifestType = dal.GetType("Dalamud.Plugin.Internal.Types.Manifest.LocalPluginManifest", true)!;
                var remoteManifestType = dal.GetType("Dalamud.Plugin.Internal.Types.Manifest.RemotePluginManifest", true)!;
                var repositoryType = dal.GetType("Dalamud.Plugin.Internal.Types.PluginRepository", true)!;
                var availableUpdateType = dal.GetType("Dalamud.Plugin.Internal.Types.AvailablePluginUpdate", false)
                    ?? dal.GetTypes().FirstOrDefault(static type => type.Name == "AvailablePluginUpdate");
                var loadReasonType = dal.GetType("Dalamud.Plugin.PluginLoadReason", true)!;
                var disposalModeType = dal.GetType("Dalamud.Plugin.Internal.Types.PluginLoaderDisposalMode", true)!;

                var pluginManager = GetInternalService("Dalamud.Plugin.Internal.PluginManager")
                    ?? throw new InvalidOperationException("Dalamud PluginManager is unavailable.");
                var profileManager = pluginManagerType.GetField("profileManager", INSTANCE_FLAGS)?.GetValue(pluginManager)
                    ?? GetInternalService("Dalamud.Plugin.Internal.Profiles.ProfileManager")
                    ?? throw new InvalidOperationException("Dalamud ProfileManager is unavailable.");

                var installedPluginsProperty = pluginManagerType.GetProperty("InstalledPlugins", INSTANCE_FLAGS)
                    ?? throw new InvalidOperationException("PluginManager.InstalledPlugins is unavailable.");
                var defaultProfileProperty = profileManagerType.GetProperty("DefaultProfile", INSTANCE_FLAGS)
                    ?? throw new InvalidOperationException("ProfileManager.DefaultProfile is unavailable.");
                var profilesProperty = profileManagerType.GetProperty("Profiles", INSTANCE_FLAGS)
                    ?? throw new InvalidOperationException("ProfileManager.Profiles is unavailable.");
                var applyAllWantStatesMethod = profileManagerType.GetMethod(
                        "ApplyAllWantStatesAsync", INSTANCE_FLAGS, null, [typeof(string)], null)
                    ?? throw new InvalidOperationException("ProfileManager.ApplyAllWantStatesAsync is unavailable.");
                var profileAddOrUpdateMethod = profileType.GetMethod(
                        "AddOrUpdateAsync", INSTANCE_FLAGS, null, [typeof(Guid), typeof(string), typeof(bool), typeof(bool)], null)
                    ?? throw new InvalidOperationException("Profile.AddOrUpdateAsync is unavailable.");

                var installerLoadReason = Enum.Parse(loadReasonType, "Installer");
                var waitBeforeDisposeMode = Enum.Parse(disposalModeType, "WaitBeforeDispose");

                cachedInstance = new(
                    pluginManager,
                    profileManager,
                    pluginManagerType,
                    profileManagerType,
                    profileType,
                    localPluginType,
                    localManifestType,
                    remoteManifestType,
                    repositoryType,
                    availableUpdateType,
                    loadReasonType,
                    disposalModeType,
                    installedPluginsProperty,
                    applyAllWantStatesMethod,
                    defaultProfileProperty,
                    profilesProperty,
                    profileAddOrUpdateMethod,
                    installerLoadReason,
                    waitBeforeDisposeMode);
                internals = cachedInstance;
                return true;
            }
            catch (Exception exception)
            {
                error     = exception.GetBaseException().Message;
                internals = null;
                return false;
            }
        }
    }

    public static object? GetInternalService(string fullTypeName)
    {
        var getter = ServiceGetters.GetOrAdd(fullTypeName, static name =>
        {
            var assembly = typeof(IDalamudPluginInterface).Assembly;
            var targetType = assembly.GetType(name, false);
            if (targetType is null)
                return null;
            var serviceGenericType = assembly.GetType("Dalamud.Service`1", false);
            var getMethod = serviceGenericType?.MakeGenericType(targetType)
                .GetMethod("Get", STATIC_FLAGS, null, Type.EmptyTypes, null);
            return () => getMethod?.Invoke(null, null) ?? DService.Instance().PI.GetService(targetType);
        });

        return getter?.Invoke();
    }

    public static string? GetInstalledFromURL(IExposedPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        var manifestProperty = ExposedManifestProps.GetOrAdd(
            plugin.GetType(),
            static type => type.GetProperty("Manifest", INSTANCE_FLAGS));
        var manifest = manifestProperty?.GetValue(plugin)
            ?? throw new InvalidOperationException($"Installed manifest is unavailable: {plugin.InternalName}");
        var sourceProperty = InstalledFromURLProps.GetOrAdd(
            manifest.GetType(),
            static type => type.GetProperty("InstalledFromUrl", INSTANCE_FLAGS));
        if (sourceProperty is null)
            throw new InvalidOperationException("InstalledFromUrl is unavailable.");
        return sourceProperty.GetValue(manifest) as string;
    }

    public static void EnableMultiMonitorViewport(object configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var type = configuration.GetType();
        var accessor = ViewportAccessors.GetOrAdd(type, static configType =>
        {
            var disabled = configType.GetProperty("IsDisableViewport", BindingFlags.Instance | BindingFlags.Public);
            var queueSave = configType.GetMethod("QueueSave", BindingFlags.Instance | BindingFlags.Public, Type.EmptyTypes);
            if (disabled is null || disabled.PropertyType != typeof(bool) ||
                disabled.GetMethod is not { IsPublic: true } getter ||
                disabled.SetMethod is not { IsPublic: true } setter ||
                queueSave is null || queueSave.ReturnType != typeof(void))
                return null;
            return new(getter, setter, queueSave);
        }) ?? throw new MissingMemberException(type.FullName, "IsDisableViewport/QueueSave");

        if (!accessor.GetDisabled(configuration))
            return;

        accessor.SetDisabled(configuration, false);
        try
        {
            accessor.QueueSave(configuration);
        }
        catch
        {
            accessor.SetDisabled(configuration, true);
            throw;
        }
    }

    public Guid GetWorkingPluginID(object? localPlugin)
    {
        if (localPlugin is null)
            return Guid.Empty;

        if (LocalWorkingIDProperty?.GetValue(localPlugin) is Guid directID && directID != Guid.Empty)
            return directID;

        var manifest = LocalManifestProperty?.GetValue(localPlugin);
        return manifest is not null && ManifestWorkingPluginIDProperty?.GetValue(manifest) is Guid manifestID
            ? manifestID
            : Guid.Empty;
    }

    public object? FindLocalPlugin
    (
        string  internalName,
        object? manifest = null
    )
    {
        if (InstalledPluginsProperty.GetValue(PluginManager) is not IEnumerable plugins)
            return null;

        foreach (var rawPlugin in plugins)
        {
            if (rawPlugin is null)
                continue;

            var name = LocalInternalNameProperty?.GetValue(rawPlugin) as string;
            if (!string.Equals(name, internalName, StringComparison.OrdinalIgnoreCase))
                continue;

            if (manifest is null || ReferenceEquals(LocalManifestProperty?.GetValue(rawPlugin), manifest))
                return rawPlugin;
        }

        return null;
    }

    private sealed class MultiMonitorViewportAccessor
    (
        MethodInfo getter,
        MethodInfo setter,
        MethodInfo queueSave
    )
    {
        public bool GetDisabled(object target) => getter.Invoke(target, null) is true;

        public void SetDisabled
        (
            object target,
            bool   value
        ) => setter.Invoke(target, [value]);

        public void QueueSave(object target) => queueSave.Invoke(target, null);
    }
}
