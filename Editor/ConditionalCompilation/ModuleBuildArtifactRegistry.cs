using System;
using System.Collections.Generic;

namespace AMZNGoDSDK.Editor
{
    /// <summary>
    /// Единый реестр артефактов, которые принадлежат опциональным модулям SDK.
    /// Успешная сборка с выключенным модулем не должна содержать ни один из них.
    /// </summary>
    public sealed class ModuleBuildArtifactSpec
    {
        public string Name;
        public string Define;
        public string RelativeModuleFolder;
        public string[] ExternalAssetPrefixes = Array.Empty<string>();
        public string[] ManagedAssemblies = Array.Empty<string>();
        // Only Java classes authored by AMZN GoD. A vendor name or Maven coordinate
        // does not establish ownership: another plugin can need the same library.
        public string[] AndroidOwnedJavaTypes = Array.Empty<string>();
    }

    public static class ModuleBuildArtifactRegistry
    {
        public static readonly IReadOnlyList<ModuleBuildArtifactSpec> All =
            new List<ModuleBuildArtifactSpec>
            {
                new ModuleBuildArtifactSpec
                {
                    Name = "Adjust",
                    Define = ModuleDefineManager.ADJUST_DEFINE,
                    RelativeModuleFolder = "Runtime/Modules/Adjust",
                    ManagedAssemblies = new[] { "AMZNGoDSDK.Module.Adjust", "AdjustSdk.Scripts" },
                },
                new ModuleBuildArtifactSpec
                {
                    Name = "AppMetrica",
                    Define = ModuleDefineManager.APPMETRICA_DEFINE,
                    RelativeModuleFolder = "Runtime/Modules/AppMetrica",
                    ManagedAssemblies = new[] { "AMZNGoDSDK.Module.AppMetrica" },
                },
                new ModuleBuildArtifactSpec
                {
                    Name = "Cross-Promo",
                    Define = ModuleDefineManager.CROSSPROMO_DEFINE,
                    RelativeModuleFolder = "Runtime/Modules/Cross-Promo",
                    ExternalAssetPrefixes = new[]
                    {
                        "Assets/AMZNGoDSDKGenerated/Resources/AMZNGoDSDK/CrossPromoBanner.prefab"
                    },
                    ManagedAssemblies = new[] { "AMZNGoDSDK.Module.CrossPromo", "UniWebView-CSharp" },
                    AndroidOwnedJavaTypes = new[]
                    {
                        "com.amzngod.exoplayer.CrossPromoExoCache",
                        "com.amzngod.exoplayer.CrossPromoExoOverlay"
                    },
                },
                new ModuleBuildArtifactSpec
                {
                    Name = "InAppPurchase",
                    Define = ModuleDefineManager.IAP_DEFINE,
                    RelativeModuleFolder = "Runtime/Modules/InAppPurchase",
                    ExternalAssetPrefixes = new[]
                    {
                        "Assets/AMZNGoDSDKGenerated/Resources/AMZNGoDSDK/SubscriptionBannerHorizontal.prefab",
                        "Assets/AMZNGoDSDKGenerated/Resources/AMZNGoDSDK/SubscriptionBannerVertical.prefab",
                        "Assets/AMZNGoDSDKGenerated/Resources/AMZNGoDSDK/SubscriptionBanners.asset"
                    },
                    ManagedAssemblies = new[] { "AMZNGoDSDK.Module.InAppPurchase" },
                    AndroidOwnedJavaTypes = new[]
                    {
                        "com.amzngod.sdk.iap.AmznGoDIapBridge"
                    },
                },
                new ModuleBuildArtifactSpec
                {
                    Name = "Firebase",
                    Define = ModuleDefineManager.FIREBASE_DEFINE,
                    RelativeModuleFolder = "Runtime/Modules/Firebase",
                    ExternalAssetPrefixes = new[]
                    {
                        "Assets/Firebase/", "Packages/com.google.firebase.",
                        "Assets/Plugins/iOS/Firebase/", "Assets/Plugins/tvOS/Firebase/",
                        "Assets/Plugins/Android/FirebaseCrashlytics.androidlib",
                        "Assets/GeneratedLocalRepo/Firebase/"
                    },
                    ManagedAssemblies = new[]
                    {
                        "AMZNGoDSDK.Module.Firebase", "Firebase.App", "Firebase.Analytics",
                        "Firebase.Crashlytics", "Firebase.RemoteConfig", "Firebase.Platform"
                    },
                },
                new ModuleBuildArtifactSpec
                {
                    Name = "InternetConnection",
                    Define = ModuleDefineManager.INTERNETCONNECTION_DEFINE,
                    RelativeModuleFolder = "Runtime/Modules/InternetConnection",
                    ExternalAssetPrefixes = new[]
                    {
                        "Assets/AMZNGoDSDKGenerated/Resources/AMZNGoDSDK/OfflineBanner.prefab"
                    },
                    ManagedAssemblies = new[] { "AMZNGoDSDK.Module.InternetConnection" },
                },
                new ModuleBuildArtifactSpec
                {
                    Name = "InGameDebugConsole",
                    Define = ModuleDefineManager.DEBUGCONSOLE_DEFINE,
                    RelativeModuleFolder = "Runtime/Modules/InGameDebugConsole",
                    ExternalAssetPrefixes = new[]
                    {
                        "Assets/AMZNGoDSDKGenerated/Resources/AMZNGoDSDK/IngameDebugConsole.prefab"
                    },
                    ManagedAssemblies = new[] { "IngameDebugConsole.Runtime" },
                },
                new ModuleBuildArtifactSpec
                {
                    Name = "Analytics",
                    Define = ModuleDefineManager.ANALYTICS_DEFINE,
                    RelativeModuleFolder = "Runtime/Modules/Analytics",
                    ManagedAssemblies = new[] { "AMZNGoDSDK.Module.Analytics" },
                },
                new ModuleBuildArtifactSpec
                {
                    Name = "AppLovin",
                    Define = ModuleDefineManager.APPLOVIN_DEFINE,
                    RelativeModuleFolder = "Runtime/Modules/AppLovin",
                    ExternalAssetPrefixes = new[]
                    {
                        "Assets/MaxSdk/", "Packages/com.applovin."
                    },
                    ManagedAssemblies = new[] { "AMZNGoDSDK.Module.AppLovin", "MaxSdk.Scripts" },
                },
            };

        public static bool IsEnabled(ModuleBuildArtifactSpec spec, SdkSettingsData settings)
        {
            if (settings == null || !settings.Enabled)
                return false;

            var map = ModuleManifestRegistry.GetModuleEnabledMap(settings);
            return map.TryGetValue(spec.Name, out bool enabled) && enabled;
        }

        public static bool OwnsAssetPath(ModuleBuildArtifactSpec spec, string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath))
                return false;

            if (OwnsSdkAssetPath(spec, assetPath))
                return true;

            foreach (var prefix in spec.ExternalAssetPrefixes)
            {
                if (assetPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        // Use this narrower check once files have been exported to Gradle. The
        // external Unity integration folders above do not own vendor libraries
        // resolved by Appodeal or other consumers in the same Android project.
        public static bool OwnsSdkAssetPath(ModuleBuildArtifactSpec spec, string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath))
                return false;

            foreach (var root in NativePluginRegistry.SdkRootPrefixes)
            {
                if (assetPath.StartsWith(root + spec.RelativeModuleFolder + "/", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
    }
}
