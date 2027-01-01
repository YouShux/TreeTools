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
        Type?            folderType,
        Type             localPluginType,
        Type             localManifestType,
        Type             remoteManifestType,
        Type             repositoryType,
        Type?            availableUpdateType,
        Type             loadReasonType,
        Type             disposalModeType,
        PropertyInfo     installedPluginsProperty,
        MethodInfo       applyAllWantStatesMethod,
        PropertyInfo?    defaultProfileProperty,
        PropertyInfo     profilesProperty,
        PropertyInfo?    foldersProperty,
        MethodInfo?      profileAddOrUpdateMethod,
        MethodInfo?      profileAddOrUpdatePluginMethod,
        MethodInfo?      setPluginEnabledStateMethod,
        object           installerLoadReason,
        object           waitBeforeDisposeMode
    )
    {
        PluginManager                  = pluginManager;
        ProfileManager                 = profileManager;
        PluginManagerType              = pluginManagerType;
        ProfileManagerType             = profileManagerType;
        ProfileType                    = profileType;
        FolderType                     = folderType;
        LocalPluginType                = localPluginType;
        LocalManifestType              = localManifestType;
        RemoteManifestType             = remoteManifestType;
        RepositoryType                 = repositoryType;
        AvailableUpdateType            = availableUpdateType;
        LoadReasonType                 = loadReasonType;
        DisposalModeType               = disposalModeType;
        InstalledPluginsProperty       = installedPluginsProperty;
        ApplyAllWantStatesMethod       = applyAllWantStatesMethod;
        DefaultProfileProperty         = defaultProfileProperty;
        ProfilesProperty               = profilesProperty;
        FoldersProperty                = foldersProperty;
        ProfileAddOrUpdateMethod       = profileAddOrUpdateMethod;
        ProfileAddOrUpdatePluginMethod = profileAddOrUpdatePluginMethod;
        SetPluginEnabledStateMethod    = setPluginEnabledStateMethod;
        InstallerLoadReason            = installerLoadReason;
        WaitBeforeDisposeMode          = waitBeforeDisposeMode;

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
        InstallPluginMethod = FindMethodWithOptionalSuffix(
            pluginManagerType, "InstallPluginAsync", [remoteManifestType, typeof(bool), loadReasonType]);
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
            UpdateSinglePluginMethod = FindMethodWithOptionalSuffix(
                pluginManagerType, "UpdateSinglePluginAsync", [availableUpdateType, typeof(bool), typeof(bool)]);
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
        HasAnyCharacterBindingsProperty    = profileManagerType.GetProperty("HasAnyCharacterBindings", INSTANCE_FLAGS);
        ProfilesField                      = profileManagerType.GetField("profiles", INSTANCE_FLAGS);
        ProfilesLockField                  = profileManagerType.GetField("profilesLock", INSTANCE_FLAGS);
        FoldersField                       = profileManagerType.GetField("folders", INSTANCE_FLAGS);
        DataLockField                      = profileManagerType.GetField("dataLock", INSTANCE_FLAGS);
        NotifyProfileDataChangedMethod     = profileManagerType.GetMethod("NotifyProfileDataChanged", INSTANCE_FLAGS, null, Type.EmptyTypes, null);
        NotifyDataChangedMethod            = profileManagerType.GetMethod("NotifyDataChanged", INSTANCE_FLAGS, null, Type.EmptyTypes, null);
        ProfilesChangedEvent               = profileManagerType.GetEvent("OnProfilesChanged", INSTANCE_FLAGS);
        AddNewProfileMethod                = profileManagerType.GetMethod("AddNewProfile", INSTANCE_FLAGS, null, Type.EmptyTypes, null)
            ?? FindMethodWithOptionalSuffix(profileManagerType, "AddNewProfile", []);
        DeleteProfileAsyncMethod           = profileManagerType.GetMethod("DeleteProfileAsync", INSTANCE_FLAGS, null, [profileType], null);
        DeleteProfileMethod                = profileManagerType.GetMethod("DeleteProfile", INSTANCE_FLAGS, null, [profileType], null);
        FindFolderMethod                   = profileManagerType.GetMethod("FindFolder", INSTANCE_FLAGS, null, [typeof(Guid)], null);
        CreateFolderMethod                 = FindMethodWithOptionalSuffix(profileManagerType, "CreateFolder", []);
        RenameFolderMethod                 = profileManagerType.GetMethod("RenameFolder", INSTANCE_FLAGS, null, [typeof(Guid), typeof(string)], null);
        DeleteFolderMethod                 = profileManagerType.GetMethod("DeleteFolder", INSTANCE_FLAGS, null, [typeof(Guid)], null);
        RemovePluginEnabledStateMethod     = profileManagerType.GetMethod("RemovePluginEnabledState", INSTANCE_FLAGS, null, [typeof(Guid)], null);
        GetWantStateFastMethod             = profileManagerType.GetMethod("GetWantStateFast", INSTANCE_FLAGS, null, [typeof(Guid)], null);
        ApplyProfileMethod                 = FindMethodWithOptionalSuffix(profileManagerType, "ApplyProfileAsync", [profileType]);
        DeactivateProfileMethod            = FindMethodWithOptionalSuffix(profileManagerType, "DeactivateProfileAsync", [profileType]);
        ProfileManagerConfigField          = profileManagerType.GetField("config", INSTANCE_FLAGS);
        ProfileConfigQueueSaveMethod       = ProfileManagerConfigField?.FieldType.GetMethod("QueueSave", INSTANCE_FLAGS);
        ProfileConfigSavedProfilesProperty = ProfileManagerConfigField?.FieldType.GetProperty("SavedProfiles", INSTANCE_FLAGS);
        ProfileConfigPluginFoldersProperty = ProfileManagerConfigField?.FieldType.GetProperty("PluginFolders", INSTANCE_FLAGS);

        ProfileGUIDProperty = profileType.GetProperty("Guid", INSTANCE_FLAGS)
            ?? profileType.GetProperty("GUID", INSTANCE_FLAGS);
        ProfileNameProperty = profileType.GetProperty("Name", INSTANCE_FLAGS);
        ProfileIsDefaultProperty = profileType.GetProperty("IsDefaultProfile", INSTANCE_FLAGS)
            ?? profileType.GetProperty("IsDefault", INSTANCE_FLAGS);
        ProfileIsEnabledProperty = profileType.GetProperty("IsEnabled", INSTANCE_FLAGS);
        ProfilePluginsProperty   = profileType.GetProperty("Plugins", INSTANCE_FLAGS);

        var profileModelType = pluginManagerType.Assembly.GetType("Dalamud.Plugin.Internal.Profiles.ProfileModel");
        ProfileModelGUIDProperty = profileModelType?.GetProperty("Guid", INSTANCE_FLAGS);
        var folderModelType = pluginManagerType.Assembly.GetType("Dalamud.Plugin.Internal.Profiles.Models.PluginFolder");
        FolderModelGUIDProperty = folderModelType?.GetProperty("GUID", INSTANCE_FLAGS)
            ?? folderModelType?.GetProperty("Guid", INSTANCE_FLAGS);
        if (folderType is not null)
        {
            SetFolderPluginsEnabledMethod = FindMethodWithOptionalSuffix(
                profileManagerType, "SetFolderPluginsEnabledAsync", [folderType, typeof(bool)]);
            FolderGUIDProperty = folderType.GetProperty("GUID", INSTANCE_FLAGS)
                ?? folderType.GetProperty("Guid", INSTANCE_FLAGS);
            FolderNameProperty = folderType.GetProperty("Name", INSTANCE_FLAGS);
            FolderGetEntriesSnapshotMethod = folderType.GetMethod(
                "GetEntriesSnapshot", INSTANCE_FLAGS, null, Type.EmptyTypes, null);
            var folderEntryType = FolderGetEntriesSnapshotMethod?.ReturnType.GetGenericArguments() is { Length: > 0 } folderEntryArguments
                ? folderEntryArguments[0]
                : null;
            FolderEntryWorkingIDProperty = folderEntryType?.GetProperty("WorkingPluginID", INSTANCE_FLAGS)
                ?? folderEntryType?.GetProperty("WorkingPluginId", INSTANCE_FLAGS);
            FolderEntryInternalNameProperty = folderEntryType?.GetProperty("InternalName", INSTANCE_FLAGS);
            FolderAddOrUpdatePluginMethod   = FindMethodWithOptionalSuffix(folderType, "AddOrUpdatePlugin", [typeof(Guid), typeof(string)]);
            FolderRemovePluginMethod        = FindMethodWithOptionalSuffix(folderType, "RemovePlugin", [typeof(Guid)]);
        }
        var pluginEntryType = ProfilePluginsProperty?.PropertyType.GetGenericArguments() is { Length: > 0 } arguments
            ? arguments[0]
            : null;
        ProfilePluginInternalNameProperty = pluginEntryType?.GetProperty("InternalName", INSTANCE_FLAGS);
        ProfilePluginWorkingIDProperty    = pluginEntryType?.GetProperty("WorkingPluginId", INSTANCE_FLAGS);
        ProfilePluginIsEnabledProperty    = pluginEntryType?.GetProperty("IsEnabled", INSTANCE_FLAGS);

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
        ProfileRemovePluginMethod = FindMethodWithOptionalSuffix(profileType, "RemovePlugin", [typeof(Guid)]);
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
                "ReloadAsync", INSTANCE_FLAGS, null, [disposalModeType], null)
            ?? localPluginType.GetMethod(
                "ReloadAsync", INSTANCE_FLAGS, null, Type.EmptyTypes, null);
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
    public Type?            FolderType                          { get; }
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
    public PropertyInfo?    DefaultProfileProperty              { get; }
    public PropertyInfo     ProfilesProperty                    { get; }
    public PropertyInfo?    FoldersProperty                     { get; }
    public FieldInfo?       ProfilesField                       { get; }
    public FieldInfo?       ProfilesLockField                   { get; }
    public FieldInfo?       FoldersField                        { get; }
    public FieldInfo?       DataLockField                       { get; }
    public PropertyInfo?    ProfileManagerIsBusyProperty        { get; }
    public PropertyInfo?    HasAnyCharacterBindingsProperty     { get; }
    public MethodInfo       ApplyAllWantStatesMethod            { get; }
    public MethodInfo?      NotifyProfileDataChangedMethod      { get; }
    public MethodInfo?      NotifyDataChangedMethod             { get; }
    public EventInfo?       ProfilesChangedEvent                { get; }
    public MethodInfo?      AddNewProfileMethod                 { get; }
    public MethodInfo?      DeleteProfileAsyncMethod            { get; }
    public MethodInfo?      DeleteProfileMethod                 { get; }
    public MethodInfo?      FindFolderMethod                    { get; }
    public MethodInfo?      CreateFolderMethod                  { get; }
    public MethodInfo?      RenameFolderMethod                  { get; }
    public MethodInfo?      DeleteFolderMethod                  { get; }
    public MethodInfo?      SetFolderPluginsEnabledMethod       { get; }
    public MethodInfo?      SetPluginEnabledStateMethod         { get; }
    public MethodInfo?      RemovePluginEnabledStateMethod      { get; }
    public MethodInfo?      GetWantStateFastMethod              { get; }
    public MethodInfo?      ApplyProfileMethod                  { get; }
    public MethodInfo?      DeactivateProfileMethod             { get; }
    public FieldInfo?       ProfileManagerConfigField           { get; }
    public MethodInfo?      ProfileConfigQueueSaveMethod        { get; }
    public PropertyInfo?    ProfileConfigSavedProfilesProperty  { get; }
    public PropertyInfo?    ProfileConfigPluginFoldersProperty  { get; }
    public PropertyInfo?    ProfileGUIDProperty                 { get; }
    public PropertyInfo?    ProfileNameProperty                 { get; }
    public PropertyInfo?    ProfileIsDefaultProperty            { get; }
    public PropertyInfo?    ProfileIsEnabledProperty            { get; }
    public PropertyInfo?    ProfilePluginsProperty              { get; }
    public PropertyInfo?    ProfilePluginInternalNameProperty   { get; }
    public PropertyInfo?    ProfilePluginWorkingIDProperty      { get; }
    public PropertyInfo?    ProfilePluginIsEnabledProperty      { get; }
    public PropertyInfo?    ProfileModelGUIDProperty            { get; }
    public PropertyInfo?    FolderModelGUIDProperty             { get; }
    public PropertyInfo?    FolderGUIDProperty                  { get; }
    public PropertyInfo?    FolderNameProperty                  { get; }
    public MethodInfo?      FolderGetEntriesSnapshotMethod      { get; }
    public PropertyInfo?    FolderEntryWorkingIDProperty        { get; }
    public PropertyInfo?    FolderEntryInternalNameProperty     { get; }
    public MethodInfo?      FolderAddOrUpdatePluginMethod       { get; }
    public MethodInfo?      FolderRemovePluginMethod            { get; }
    public MethodInfo?      ProfileWantsPluginMethod            { get; }
    public MethodInfo?      ProfileCheckWantsActiveMethod       { get; }
    public MethodInfo?      ProfileClearEphemeralOverrideMethod { get; }
    public MethodInfo?      ProfileAddOrUpdateMethod            { get; }
    public MethodInfo?      ProfileAddOrUpdatePluginMethod      { get; }
    public MethodInfo?      ProfileRemoveMethod                 { get; }
    public MethodInfo?      ProfileRemovePluginMethod           { get; }
    public MethodInfo?      ProfileSetStateAsyncMethod          { get; }
    public bool             UsesPluginFolders                   => FolderType is not null && FoldersProperty is not null;
    public bool             UsesPluginStateStore                => DefaultProfileProperty is null && SetPluginEnabledStateMethod is not null;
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
                var profileType = dal.GetType("Dalamud.Plugin.Internal.Profiles.Profile", false)
                    ?? dal.GetType("Dalamud.Plugin.Internal.Profiles.PluginProfile", false)
                    ?? throw new InvalidOperationException("Dalamud Profile type is unavailable.");
                var folderType = dal.GetType("Dalamud.Plugin.Internal.Profiles.PluginFolder", false);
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
                var defaultProfileProperty = profileManagerType.GetProperty("DefaultProfile", INSTANCE_FLAGS);
                var profilesProperty = profileManagerType.GetProperty("Profiles", INSTANCE_FLAGS)
                    ?? throw new InvalidOperationException("ProfileManager.Profiles is unavailable.");
                var foldersProperty = profileManagerType.GetProperty("Folders", INSTANCE_FLAGS);
                var applyAllWantStatesMethod = profileManagerType.GetMethod(
                        "ApplyAllWantStatesAsync", INSTANCE_FLAGS, null, [typeof(string)], null)
                    ?? throw new InvalidOperationException("ProfileManager.ApplyAllWantStatesAsync is unavailable.");
                var profileAddOrUpdateMethod = profileType.GetMethod(
                    "AddOrUpdateAsync", INSTANCE_FLAGS, null, [typeof(Guid), typeof(string), typeof(bool), typeof(bool)], null);
                var profileAddOrUpdatePluginMethod = FindMethodWithOptionalSuffix(
                    profileType, "AddOrUpdatePlugin", [typeof(Guid), typeof(string), typeof(bool)]);
                var setPluginEnabledStateMethod = FindMethodWithOptionalSuffix(
                    profileManagerType, "SetPluginEnabledStateAsync", [typeof(Guid), typeof(string), typeof(bool)]);
                if ((defaultProfileProperty is null || profileAddOrUpdateMethod is null) &&
                    setPluginEnabledStateMethod is null)
                    throw new InvalidOperationException("Dalamud ProfileManager state contract is unavailable.");

                var installerLoadReason = Enum.Parse(loadReasonType, "Installer");
                var waitBeforeDisposeMode = Enum.Parse(disposalModeType, "WaitBeforeDispose");

                cachedInstance = new(
                    pluginManager,
                    profileManager,
                    pluginManagerType,
                    profileManagerType,
                    profileType,
                    folderType,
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
                    foldersProperty,
                    profileAddOrUpdateMethod,
                    profileAddOrUpdatePluginMethod,
                    setPluginEnabledStateMethod,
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

    public List<object> GetAllProfiles()
    {
        var list = new List<object>();
        if (DefaultProfileProperty?.GetValue(ProfileManager) is { } defaultProfile)
            list.Add(defaultProfile);
        if (ProfilesProperty.GetValue(ProfileManager) is IEnumerable profiles)
        {
            foreach (var profile in profiles)
            {
                if (profile is not null && !list.Any(existing => ReferenceEquals(existing, profile)))
                    list.Add(profile);
            }
        }
        return list;
    }

    public List<object> GetAllFolders()
    {
        var list = new List<object>();
        if (FoldersProperty?.GetValue(ProfileManager) is IEnumerable folders)
        {
            foreach (var folder in folders)
            {
                if (folder is not null && !list.Any(existing => ReferenceEquals(existing, folder)))
                    list.Add(folder);
            }
        }
        return list;
    }

    public Task InstallPluginAsync
    (
        object            remoteManifest,
        bool              useTesting,
        object            loadReason,
        CancellationToken cancellationToken = default
    )
    {
        if (InstallPluginMethod is null)
            throw new InvalidOperationException("PluginManager.InstallPluginAsync is unavailable.");
        var arguments = BuildOptionalArguments(InstallPluginMethod, [remoteManifest, useTesting, loadReason], cancellationToken);
        return InvokeTaskAsync(InstallPluginMethod, PluginManager, arguments);
    }

    public Task UpdateSinglePluginAsync
    (
        object            availableUpdate,
        bool              notify,
        bool              dryRun,
        CancellationToken cancellationToken = default
    )
    {
        if (UpdateSinglePluginMethod is null)
            throw new InvalidOperationException("PluginManager.UpdateSinglePluginAsync is unavailable.");
        var arguments = BuildOptionalArguments(UpdateSinglePluginMethod, [availableUpdate, notify, dryRun], cancellationToken);
        return InvokeTaskAsync(UpdateSinglePluginMethod, PluginManager, arguments);
    }

    public async Task SetPluginWantStateAsync
    (
        Guid   workingPluginID,
        string internalName,
        bool   enabled,
        bool   onlyRelevantLegacyProfiles = true
    )
    {
        if (UsesPluginStateStore)
        {
            var arguments = BuildOptionalArguments(SetPluginEnabledStateMethod!, [workingPluginID, internalName, enabled]);
            await InvokeTaskAsync(SetPluginEnabledStateMethod!, ProfileManager, arguments).ConfigureAwait(false);
            return;
        }

        var defaultProfile = DefaultProfileProperty?.GetValue(ProfileManager);
        foreach (var profile in GetAllProfiles())
        {
            if (onlyRelevantLegacyProfiles)
            {
                var isDefault = ReferenceEquals(profile, defaultProfile) ||
                                ProfileIsDefaultProperty?.GetValue(profile) as bool? == true;
                var wants = ProfileWantsPluginMethod?.Invoke(profile, [workingPluginID]) as bool?;
                if (enabled)
                {
                    var isEnabled = ProfileIsEnabledProperty?.GetValue(profile) as bool? == true;
                    if (!isDefault && (!isEnabled || wants != false))
                        continue;
                }
                else if (!isDefault && wants != true)
                {
                    continue;
                }
            }

            ProfileClearEphemeralOverrideMethod?.Invoke(profile, [workingPluginID]);
            if (ProfileAddOrUpdateMethod is not null)
                await InvokeTaskAsync(ProfileAddOrUpdateMethod, profile, [workingPluginID, internalName, enabled, false]).ConfigureAwait(false);
        }
    }

    public async Task RemovePluginFromProfilesAsync
    (
        Guid              workingPluginID,
        string            internalName,
        bool              fallbackToDisable = true,
        CancellationToken cancellationToken = default
    )
    {
        if (UsesPluginStateStore)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RemovePluginEnabledStateMethod?.Invoke(ProfileManager, [workingPluginID]);
            if (UsesPluginFolders && FolderRemovePluginMethod is not null)
            {
                foreach (var folder in GetAllFolders())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var arguments = BuildOptionalArguments(FolderRemovePluginMethod, [workingPluginID, internalName]);
                        FolderRemovePluginMethod.Invoke(folder, arguments);
                    }
                    catch
                    {
                    }
                }
            }
            else if (ProfileRemovePluginMethod is not null)
            {
                foreach (var profile in GetAllProfiles())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var arguments = BuildOptionalArguments(ProfileRemovePluginMethod, [workingPluginID, internalName]);
                        ProfileRemovePluginMethod.Invoke(profile, arguments);
                    }
                    catch
                    {
                    }
                }
            }
            return;
        }

        var defaultProfile = DefaultProfileProperty?.GetValue(ProfileManager);
        var orderedProfiles = GetAllProfiles()
            .OrderBy(profile => ReferenceEquals(profile, defaultProfile) ||
                                ProfileIsDefaultProperty?.GetValue(profile) as bool? == true ? 1 : 0)
            .ToList();

        foreach (var profile in orderedProfiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ProfileWantsPluginMethod is not null &&
                ProfileWantsPluginMethod.Invoke(profile, [workingPluginID]) is not bool)
                continue;

            ProfileClearEphemeralOverrideMethod?.Invoke(profile, [workingPluginID]);
            if (ProfileRemoveMethod is not null)
            {
                try
                {
                    await InvokeTaskAsync(ProfileRemoveMethod, profile, [workingPluginID, false, false]).ConfigureAwait(false);
                    continue;
                }
                catch
                {
                }
            }

            if (fallbackToDisable && ProfileAddOrUpdateMethod is not null)
            {
                try
                {
                    await InvokeTaskAsync(ProfileAddOrUpdateMethod, profile, [workingPluginID, internalName, false, false]).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }
    }

    public static object?[] BuildOptionalArguments
    (
        MethodInfo            method,
        ReadOnlySpan<object?> prefix,
        CancellationToken     cancellationToken = default
    )
    {
        var parameters = method.GetParameters();
        var arguments = new object?[parameters.Length];
        var copyCount = Math.Min(prefix.Length, parameters.Length);
        for (var index = 0; index < copyCount; index++)
            arguments[index] = prefix[index];

        for (var index = copyCount; index < parameters.Length; index++)
        {
            var parameter = parameters[index];
            if (parameter.ParameterType == typeof(CancellationToken))
                arguments[index] = cancellationToken;
            else if (parameter.HasDefaultValue)
                arguments[index] = parameter.DefaultValue is DBNull or Missing ? null : parameter.DefaultValue;
            else if (parameter.ParameterType.IsValueType)
                arguments[index] = Activator.CreateInstance(parameter.ParameterType);
        }
        return arguments;
    }

    private static MethodInfo? FindMethodWithOptionalSuffix
    (
        Type        ownerType,
        string      name,
        params Type[] requiredPrefix
    )
    {
        MethodInfo? fallback = null;
        foreach (var method in ownerType.GetMethods(INSTANCE_FLAGS))
        {
            if (!string.Equals(method.Name, name, StringComparison.Ordinal) || method.IsGenericMethod)
                continue;

            var parameters = method.GetParameters();
            if (parameters.Length < requiredPrefix.Length)
                continue;

            var prefixMatches = true;
            for (var index = 0; index < requiredPrefix.Length; index++)
            {
                if (parameters[index].ParameterType != requiredPrefix[index])
                {
                    prefixMatches = false;
                    break;
                }
            }
            if (!prefixMatches)
                continue;

            if (parameters.Length == requiredPrefix.Length)
                return method;

            var suffixOptional = true;
            for (var index = requiredPrefix.Length; index < parameters.Length; index++)
            {
                if (!parameters[index].HasDefaultValue)
                {
                    suffixOptional = false;
                    break;
                }
            }
            if (suffixOptional && (fallback is null || parameters.Length < fallback.GetParameters().Length))
                fallback = method;
        }
        return fallback;
    }

    private static async Task InvokeTaskAsync(MethodInfo method, object target, object?[] arguments)
    {
        if (method.Invoke(target, arguments) is Task task)
            await task.ConfigureAwait(false);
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
