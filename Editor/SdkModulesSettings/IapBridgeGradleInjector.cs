#if UNITY_ANDROID
using System;
using System.IO;
using System.Text;
using UnityEditor.Android;
using UnityEngine;

namespace AMZNGoDSDK.Editor
{
    /// <summary>
    /// Makes the Java side of the InAppPurchase module survive the consumer's build settings.
    /// Runs on the generated Gradle project when the module is enabled and does two things.
    ///
    /// 1. Keep rules. C# reaches the IAP bridge by class name
    ///    (AndroidJavaClass("com.amzngod.sdk.iap.AmznGoDIapBridge")), and the legacy Amazon
    ///    plugin serializes its model classes with Gson through reflection and TypeToken.
    ///    With minification enabled in the game, R8 would rename or strip them and IAP would
    ///    stop working without a build error. Amazon ships plain .jar files, which cannot
    ///    carry consumer rules, so the rules are appended to unityLibrary/proguard-unity.txt.
    ///    That file is declared as consumerProguardFiles of unityLibrary, so the launcher
    ///    module applies it whenever minification is on. Nothing changes when it is off.
    ///
    /// 2. Bridge presence check. AmznGoDIapBridge.java is compiled only if its importer is
    ///    enabled for Android. If the file did not reach the Gradle project (for example,
    ///    a .meta regenerated with other platform settings after repackaging), the build
    ///    would succeed and IAP would fail at runtime. The check reports that at build time.
    ///
    /// The injector never fails the build: a problem here is reported as an error in the log.
    /// </summary>
    public class IapBridgeGradleInjector : IPostGenerateGradleAndroidProject
    {
        public int callbackOrder => 0;

        private const string LogTag = "[AMZN GoD SDK] [IapBridgeGradleInjector]";
        private const string ProguardFileName = "proguard-unity.txt";
        private const string BridgeSourceFileName = "AmznGoDIapBridge.java";
        private const string RulesMarker = "# >>> AMZN GoD SDK: InAppPurchase keep rules";

        private static readonly string[] KeepRules =
        {
            RulesMarker,
            "# Bridge class is looked up from C# by name.",
            "-keep class com.amzngod.sdk.iap.AmznGoDIapBridge { *; }",
            "# Appstore SDK and the legacy IAP plugin: reflection, Gson models, manifest receivers.",
            "-keep class com.amazon.** { *; }",
            "-dontwarn com.amazon.**",
            "# Gson TypeToken reads generic signatures of anonymous subclasses.",
            "-keepattributes Signature,InnerClasses,EnclosingMethod,*Annotation*",
            "# <<< AMZN GoD SDK: InAppPurchase keep rules",
        };

        public void OnPostGenerateGradleAndroidProject(string path)
        {
            try
            {
                var settings = SdkSettingsManager.LoadRuntimeSettings();
                if (settings == null || !settings.Enabled)
                    return;
                if (settings.InAppPurchase == null || !settings.InAppPurchase.Enabled)
                    return;

                AppendKeepRules(path);
                VerifyBridgeSource(path);
            }
            catch (Exception e)
            {
                Debug.LogError($"{LogTag} Failed to prepare the Amazon IAP bridge in the Gradle project: {e.Message}. " +
                               "If minification is enabled, add the keep rules from the InAppPurchase README manually.");
            }
        }

        private static void AppendKeepRules(string unityLibraryPath)
        {
            string proguardPath = Path.Combine(unityLibraryPath, ProguardFileName);
            string existing = File.Exists(proguardPath) ? File.ReadAllText(proguardPath) : string.Empty;

            if (existing.Contains(RulesMarker))
                return;

            var builder = new StringBuilder(existing);
            if (builder.Length > 0 && builder[builder.Length - 1] != '\n')
                builder.Append('\n');

            builder.Append('\n');
            foreach (string rule in KeepRules)
                builder.Append(rule).Append('\n');

            File.WriteAllText(proguardPath, builder.ToString(), new UTF8Encoding(false));
            Debug.Log($"{LogTag} Added Amazon IAP keep rules to {ProguardFileName}.");
        }

        private static void VerifyBridgeSource(string unityLibraryPath)
        {
            string sourceRoot = Path.Combine(unityLibraryPath, "src");
            if (Directory.Exists(sourceRoot) &&
                Directory.GetFiles(sourceRoot, BridgeSourceFileName, SearchOption.AllDirectories).Length > 0)
                return;

            Debug.LogError($"{LogTag} {BridgeSourceFileName} is missing from the generated Gradle project. " +
                           "In-app purchases will not initialize on the device. Select " +
                           "Runtime/Modules/InAppPurchase/Plugins/Android/" + BridgeSourceFileName +
                           " in the Project window and enable the Android platform in its import settings.");
        }
    }
}
#endif
