using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using AMZNGoDSDK.Runtime;

namespace AMZNGoDSDK.Editor
{
    public static class SdkSettingsManager
    {
        private const string ConfigFileName = "amzn_god_sdk.json";
        private const string ResourcesPath = "Assets/Resources/";

        [InitializeOnLoadMethod]
        private static void Initialize()
        {
            ScheduleConfigUrlMigration();
        }

        internal static void ScheduleConfigUrlMigration()
        {
            EditorApplication.delayCall -= MigrateConfigUrlOnLoad;
            EditorApplication.delayCall += MigrateConfigUrlOnLoad;
        }

        private static void MigrateConfigUrlOnLoad()
        {
            if (SessionState.GetBool(SdkPackageExporter.ExportInProgressKey, false))
            {
                ScheduleConfigUrlMigration();
                return;
            }

            try
            {
                LoadRuntimeSettings();
            }
            catch (Exception e)
            {
                Debug.LogError($"[AMZNGoDSDK] Не удалось обновить Cross-Promo Config URL: {e.Message}");
            }
        }

        private static bool ConfigFileIsAlreadyExist()
        {
            try
            {
                string fullPath = Path.Combine(ResourcesPath, ConfigFileName);
                
                return File.ReadAllText(fullPath).Length > 0;
            }
            catch (Exception e)
            {
                return false;
            }
        }

        public static SdkSettingsData LoadSettings()
        {
            var runtimeSettings = LoadRuntimeSettings();

            if (runtimeSettings == null)
            {
                var defaults = new SdkSettingsData();
                MigrateConfigUrl(defaults);
                return defaults;
            }

            // Load runtime settings and convert to editor settings
            return ConvertToEditorSettings(runtimeSettings);
        }

        /// <summary>Путь к конфигу в проекте (asset path, а не абсолютный).</summary>
        internal static string ConfigAssetPath => Path.Combine(ResourcesPath, ConfigFileName).Replace('\\', '/');

        /// <summary>
        /// Читает runtime-конфиг и сохраняет обязательные миграции перед использованием.
        /// Возвращает null, если конфига ещё нет — вызывающий сам решает, ошибка это или нет.
        ///
        /// Читаем с диска, а не через Resources.Load: TextAsset кэшируется, и сразу после
        /// WriteRuntimeSettings (сброс App Type на старте редактора) Resources отдал бы
        /// старое значение, пока Unity не доимпортирует ассет.
        /// </summary>
        internal static Runtime.SdkSettingsData LoadRuntimeSettings()
        {
            string fullPath = Path.Combine(ResourcesPath, ConfigFileName);

            if (!File.Exists(fullPath))
                return null;

            var settings = JsonUtility.FromJson<Runtime.SdkSettingsData>(File.ReadAllText(fullPath));
            if (settings == null)
                return null;

            settings.CrossPromo ??= new Runtime.CrossPromoSettingData();
            if (settings.CrossPromo.ConfigUrlMigrationVersion < Runtime.CrossPromoSettingData.CurrentConfigUrlMigrationVersion)
            {
                settings.CrossPromo.ConfigUrl = Runtime.CrossPromoSettingData.DefaultConfigUrl;
                settings.CrossPromo.ConfigUrlMigrationVersion = Runtime.CrossPromoSettingData.CurrentConfigUrlMigrationVersion;
                // Без SaveSettings: миграция не зависит от модулей, нативных SDK и валидации IAP.
                WriteRuntimeSettings(settings);
            }

            return settings;
        }

        internal static void MigrateConfigUrl(SdkSettingsData settings)
        {
            if (settings == null)
                return;

            settings.CrossPromo ??= new CrossPromoSettingData();
            if (settings.CrossPromo.ConfigUrlMigrationVersion >= Runtime.CrossPromoSettingData.CurrentConfigUrlMigrationVersion)
                return;

            settings.CrossPromo.ConfigUrl = Runtime.CrossPromoSettingData.DefaultConfigUrl;
            settings.CrossPromo.ConfigUrlMigrationVersion = Runtime.CrossPromoSettingData.CurrentConfigUrlMigrationVersion;
        }

        /// <summary>
        /// Пишет runtime-конфиг напрямую, без валидации нативных зависимостей, обновления
        /// define-символов и перекладывания папок модулей. Для служебных правок отдельных
        /// полей (см. AnalyticsAppTypeSessionReset): полный SaveSettings на старте редактора
        /// дёргал бы диалоги и рекомпиляцию.
        /// </summary>
        internal static void WriteRuntimeSettings(Runtime.SdkSettingsData runtimeSettings)
        {
            if (runtimeSettings == null)
                return;

            if (!Directory.Exists(ResourcesPath))
                Directory.CreateDirectory(ResourcesPath);

            File.WriteAllText(Path.Combine(ResourcesPath, ConfigFileName), JsonUtility.ToJson(runtimeSettings, true));
            AssetDatabase.ImportAsset(ConfigAssetPath, ImportAssetOptions.ForceUpdate);
        }

        // Internal ради EditMode-тестов: забытое в конвертере поле молча теряется при Save Settings.
        internal static SdkSettingsData ConvertToEditorSettings(Runtime.SdkSettingsData runtimeSettings)
        {
            var editorSettings = new SdkSettingsData
            {
                Enabled = runtimeSettings.Enabled,
                Adjust = ConvertAdjustSettingsToEditor(runtimeSettings.Adjust),
                AppMetrica = ConvertAppMetricaSettingsToEditor(runtimeSettings.AppMetrica),
                CrossPromo = ConvertCrossPromoSettingsToEditor(runtimeSettings.CrossPromo),
                InAppPurchase = ConvertInAppPurchaseSettingsToEditor(runtimeSettings.InAppPurchase),
                Firebase = ConvertFirebaseSettingsToEditor(runtimeSettings.Firebase),
                InternetConnection = ConvertInternetConnectionSettingsToEditor(runtimeSettings.InternetConnection),
                DebugConsole = ConvertDebugConsoleSettingsToEditor(runtimeSettings.DebugConsole),
                Analytics = ConvertAnalyticsSettingsToEditor(runtimeSettings.Analytics),
                AppLovin = ConvertAppLovinSettingsToEditor(runtimeSettings.AppLovin)
            };

            return editorSettings;
        }

        private static AdjustSettingData ConvertAdjustSettingsToEditor(Runtime.AdjustSettingData runtimeSettings)
        {
            var adjustEnvironment = runtimeSettings.Environment == Runtime.AdjustSettingData.AdjustEnvironment.Production
                ? AdjustSettingData.AdjustEnvironment.Production
                : AdjustSettingData.AdjustEnvironment.Sandbox;

            return new AdjustSettingData
            {
                Enabled = runtimeSettings.Enabled,
                Key = runtimeSettings.Key,
                Environment = adjustEnvironment,
                AllowSandboxInRelease = runtimeSettings.AllowSandboxInRelease
            };
        }

        private static AppMetricaSettingData ConvertAppMetricaSettingsToEditor(Runtime.AppMetricaSettingData runtimeSettings)
        {
            return new AppMetricaSettingData
            {
                Enabled = runtimeSettings.Enabled,
                Key = runtimeSettings.Key
            };
        }

        private static CrossPromoSettingData ConvertCrossPromoSettingsToEditor(Runtime.CrossPromoSettingData runtimeSettings)
        {
            return new CrossPromoSettingData
            {
                Enabled = runtimeSettings.Enabled,
                ConfigUrlMigrationVersion = runtimeSettings.ConfigUrlMigrationVersion,
                ConfigUrl = string.IsNullOrWhiteSpace(runtimeSettings.ConfigUrl)
                    ? Runtime.CrossPromoSettingData.DefaultConfigUrl : runtimeSettings.ConfigUrl,
                // DefaultPromotedAppId убран из настроек; VideoBackend всегда ExoPlayer.
                VideoBackend = Runtime.VideoPlayerBackend.ExoPlayer
            };
        }

        private static InAppPurchaseSettingData ConvertInAppPurchaseSettingsToEditor(Runtime.InAppPurchaseSettingData runtimeSettings)
        {
            var editorSettings = new InAppPurchaseSettingData
            {
                Enabled = runtimeSettings.Enabled,
                SubscriptionBannerCloseButtonDelay =
                    Runtime.InAppPurchaseSettingData.NormalizeSubscriptionBannerCloseButtonDelay(
                        runtimeSettings.SubscriptionBannerCloseButtonDelay)
            };

            foreach (var runtimeProduct in runtimeSettings.SubscriptionProducts)
            {
                editorSettings.SubscriptionProducts.Add(new SubscriptionProduct
                {
                    ProductId = runtimeProduct.ProductId,
                    DisplayName = runtimeProduct.DisplayName,
                    // TermDays намеренно НЕ подменяется из устаревшего DurationDays: во всех
                    // старых конфигах там лежит дефолтная 30, а подписки портфеля недельные.
                    // Нулевой TermDays заставит один раз проставить настоящий срок (IAP-15).
                    TermDays = runtimeProduct.TermDays,
                    TestTermMinutes = runtimeProduct.TestTermMinutes,
                    Enabled = runtimeProduct.Enabled,
                    MiniGameId = runtimeProduct.MiniGameId,
                    PriceUsd = runtimeProduct.PriceUsd,
                    TermSku = runtimeProduct.TermSku
                });
            }

            foreach (var runtimeProduct in runtimeSettings.ConsumableProducts)
            {
                editorSettings.ConsumableProducts.Add(new ConsumableProduct
                {
                    ProductId = runtimeProduct.ProductId,
                    DisplayName = runtimeProduct.DisplayName,
                    Enabled = runtimeProduct.Enabled
                });
            }

            foreach (var runtimeProduct in runtimeSettings.NonConsumableProducts)
            {
                editorSettings.NonConsumableProducts.Add(new NonConsumableProduct
                {
                    ProductId = runtimeProduct.ProductId,
                    DisplayName = runtimeProduct.DisplayName,
                    Enabled = runtimeProduct.Enabled,
                    MiniGameId = runtimeProduct.MiniGameId,
                    PriceUsd = runtimeProduct.PriceUsd
                });
            }

            // Плейсменты баннеров подписки живут не в JSON, а в ассете со спрайтами.
            SubscriptionBannerSettingsStore.ReadInto(editorSettings);

            return editorSettings;
        }

        private static AppLovinSettingData ConvertAppLovinSettingsToEditor(Runtime.AppLovinSettingData runtimeSettings)
        {
            // Блока может не быть вовсе: конфиг, сохранённый версией SDK без медиации,
            // отдаёт здесь null, и без подстановки дефолта окно настроек падало бы на первом
            // же обращении к полям.
            runtimeSettings ??= new Runtime.AppLovinSettingData();

            return new AppLovinSettingData
            {
                Enabled = runtimeSettings.Enabled,
                SdkKey = runtimeSettings.SdkKey,
                AdMobAndroidAppId = runtimeSettings.AdMobAndroidAppId,
                InterstitialAdUnitId = runtimeSettings.InterstitialAdUnitId,
                RewardedAdUnitId = runtimeSettings.RewardedAdUnitId,
                BannerAdUnitId = runtimeSettings.BannerAdUnitId,
                BannerPosition = runtimeSettings.BannerPosition,
                BannerFallbackDisabled = runtimeSettings.BannerFallbackDisabled,
                CrossPromoBannerDisabled = runtimeSettings.CrossPromoBannerDisabled,
                InterstitialAdPlacement = Runtime.AppLovinSettingData.NormalizeAdPlacement(
                    runtimeSettings.InterstitialAdPlacement, Runtime.AppLovinSettingData.DefaultInterstitialAdPlacement),
                RewardedAdPlacement = Runtime.AppLovinSettingData.NormalizeAdPlacement(
                    runtimeSettings.RewardedAdPlacement, Runtime.AppLovinSettingData.DefaultRewardedAdPlacement),
                VerboseLogging = runtimeSettings.VerboseLogging
            };
        }

        private static FirebaseSettingData ConvertFirebaseSettingsToEditor(Runtime.FirebaseSettingData runtimeSettings)
        {
            runtimeSettings ??= new Runtime.FirebaseSettingData();

            return new FirebaseSettingData
            {
                Enabled = runtimeSettings.Enabled,
                EnableAnalytics = runtimeSettings.EnableAnalytics,
                EnableCrashlytics = runtimeSettings.EnableCrashlytics,
                EnableRemoteConfig = runtimeSettings.EnableRemoteConfig,
                AdjustEnableRemoteConfigKey = string.IsNullOrWhiteSpace(runtimeSettings.AdjustEnableRemoteConfigKey)
                    ? Runtime.FirebaseSettingData.AdjustEnableTestId : runtimeSettings.AdjustEnableRemoteConfigKey,
                MonetizationRemoteConfigKey = string.IsNullOrWhiteSpace(runtimeSettings.MonetizationRemoteConfigKey)
                    ? Runtime.FirebaseSettingData.DefaultMonetizationRemoteConfigKey : runtimeSettings.MonetizationRemoteConfigKey,
                RemoteConfigFetchTimeoutSeconds = runtimeSettings.RemoteConfigFetchTimeoutSeconds > 0
                    ? runtimeSettings.RemoteConfigFetchTimeoutSeconds : Runtime.FirebaseSettingData.DefaultFetchTimeoutSeconds,
                RemoteConfigMinimumFetchIntervalSeconds = runtimeSettings.RemoteConfigMinimumFetchIntervalSeconds > 0
                    ? runtimeSettings.RemoteConfigMinimumFetchIntervalSeconds : Runtime.FirebaseSettingData.DefaultMinimumFetchIntervalSeconds,
                ABTestConstantsPath = string.IsNullOrWhiteSpace(runtimeSettings.ABTestConstantsPath)
                    ? Runtime.FirebaseSettingData.DefaultABTestConstantsPath : runtimeSettings.ABTestConstantsPath,
                ABTests = CloneABTests(runtimeSettings.ABTests)
            };
        }

        private static InternetConnectionSettingData ConvertInternetConnectionSettingsToEditor(Runtime.InternetConnectionSettingData runtimeSettings)
        {
            return new InternetConnectionSettingData
            {
                Enabled = runtimeSettings.Enabled,
                CheckIntervalSeconds = runtimeSettings.CheckIntervalSeconds,
                UseHttpProbe = runtimeSettings.UseHttpProbe,
                ProbeUrl = runtimeSettings.ProbeUrl,
                ProbeTimeoutSeconds = runtimeSettings.ProbeTimeoutSeconds,
                PauseGameWhenOffline = runtimeSettings.PauseGameWhenOffline,
                ShowBanner = runtimeSettings.ShowBanner,
                BannerMessage = runtimeSettings.BannerMessage,
                ShowRetryButton = runtimeSettings.ShowRetryButton,
                RetryButtonLabel = runtimeSettings.RetryButtonLabel,
                BannerSortingOrder = runtimeSettings.BannerSortingOrder,
            };
        }

        public static bool ValidateInAppPurchaseProductIds(InAppPurchaseSettingData settings, out string message)
        {
            var subscriptionIds = settings.SubscriptionProducts
                .Select(x => x.ProductId?.Trim())
                .Where(x => !string.IsNullOrEmpty(x))
                .ToArray();

            var consumableIds = settings.ConsumableProducts
                .Select(x => x.ProductId?.Trim())
                .Where(x => !string.IsNullOrEmpty(x))
                .ToArray();

            var nonConsumableIds = settings.NonConsumableProducts
                .Select(x => x.ProductId?.Trim())
                .Where(x => !string.IsNullOrEmpty(x))
                .ToArray();

            var ids = subscriptionIds
                .Concat(consumableIds)
                .Concat(nonConsumableIds)
                .GroupBy(x => x, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToArray();

            if (ids.Length > 0)
            {
                message = $"Невозможно сохранить: повторяются идентификаторы продуктов ({string.Join(", ", ids)}). Каждый ProductId должен быть уникальным.";
                return false;
            }

            // IAP-15: у включённой подписки обязателен срок периода — от него считаются
            // оплаченные периоды. Выключенный продукт сохранение не блокирует.
            var missingTerm = settings.SubscriptionProducts
                .Where(x => x.Enabled && !string.IsNullOrWhiteSpace(x.ProductId) && x.TermDays <= 0)
                .Select(x => x.ProductId.Trim())
                .ToArray();

            if (missingTerm.Length > 0)
            {
                message = $"Невозможно сохранить: у подписок не задан срок периода Term (days): {string.Join(", ", missingTerm)}. " +
                          "Укажи реальный период подписки из консоли Amazon (например, 7 для недельной).";
                return false;
            }

            if (!ValidateMiniGameProducts(settings, out message))
                return false;

            // Имена плейсментов баннера: по ним игра зовёт ShowSubBanner(sku, placement).
            return SubscriptionBannerSettingsStore.Validate(settings, out message);
        }

        private static readonly System.Text.RegularExpressions.Regex MiniGameIdMask =
            new System.Text.RegularExpressions.Regex("^[a-z0-9_]{1,40}$");

        /// <summary>
        /// Мини-игры хаба — подписки и разовые покупки с непустым MiniGameId. Id — маска
        /// ^[a-z0-9_]{1,40}$ и уникальность среди товаров обоих типов: по нему игра зовёт
        /// хаб, он же уходит в события покупки. Пустой MiniGameId — обычный товар.
        /// </summary>
        public static bool ValidateMiniGameProducts(InAppPurchaseSettingData settings, out string message)
        {
            message = null;
            if (settings == null)
                return true;

            var seen = new HashSet<string>(StringComparer.Ordinal);

            if (settings.SubscriptionProducts != null)
                foreach (var product in settings.SubscriptionProducts)
                    if (product != null && !ValidateMiniGameProduct(
                            product.MiniGameId, product.ProductId, product.PriceUsd, seen, out message))
                        return false;

            if (settings.NonConsumableProducts != null)
                foreach (var product in settings.NonConsumableProducts)
                    if (product != null && !ValidateMiniGameProduct(
                            product.MiniGameId, product.ProductId, product.PriceUsd, seen, out message))
                        return false;

            return true;
        }

        private static bool ValidateMiniGameProduct(string rawMiniGameId, string rawProductId, float priceUsd,
            HashSet<string> seen, out string message)
        {
            message = null;

            if (string.IsNullOrWhiteSpace(rawMiniGameId))
                return true;

            string miniGameId = rawMiniGameId.Trim();
            string productId = rawProductId?.Trim();

            if (!MiniGameIdMask.IsMatch(miniGameId))
            {
                message = $"Невозможно сохранить: MiniGameId '{miniGameId}' (товар '{productId}') не подходит под маску " +
                              "^[a-z0-9_]{1,40}$ — только строчные латинские буквы, цифры и '_', до 40 символов.";
                return false;
            }

            if (string.IsNullOrEmpty(productId))
            {
                message = $"Невозможно сохранить: у мини-игры '{miniGameId}' не задан Product ID (SKU).";
                return false;
            }

            if (!seen.Add(miniGameId))
            {
                message = $"Невозможно сохранить: MiniGameId '{miniGameId}' повторяется. У каждой мини-игры свой id.";
                return false;
            }

            if (float.IsNaN(priceUsd) || float.IsInfinity(priceUsd) || priceUsd < 0f)
            {
                message = $"Невозможно сохранить: у мини-игры '{miniGameId}' неверный Price USD. Укажи базовую цену товара из консоли Amazon или 0.";
                return false;
            }

            return true;
        }

        public static bool SaveSettings(SdkSettingsData settings)
        {
            if (settings == null) return false;
            // Старое сериализованное окно/визард не должно вернуть прежний URL после upgrade.
            MigrateConfigUrl(settings);
            if (!ValidateABTests(settings.Firebase, out var abError))
            {
                Debug.LogError($"[SdkSettingsManager] Save rejected: {abError}");
                return false;
            }
            // Барьер IAP-15 живёт здесь, а не только в кнопке окна: SaveSettings публичный,
            // и обходной вызов (визард, тулинг модулей) не должен сохранять подписку без
            // срока. Окно валидирует то же самое раньше — ради диалога с текстом.
            if (settings?.InAppPurchase != null
                && !ValidateInAppPurchaseProductIds(settings.InAppPurchase, out var iapError))
            {
                Debug.LogError($"[SdkSettingsManager] Save rejected: {iapError}");
                return false;
            }

            if (!NativeDependencyValidator.ValidateAndPrompt(settings))
            {
                Debug.Log("[SdkSettingsManager] Save cancelled by user due to native dependency conflicts.");
                return false;
            }

            // Convert Editor settings to Runtime settings
            var runtimeSettings = ConvertToRuntimeSettings(settings);

            string json = JsonUtility.ToJson(runtimeSettings, true);

            string fullPath = Path.Combine(ResourcesPath, ConfigFileName);

            string previousConstantsPath = LoadRuntimeSettings()?.Firebase?.ABTestConstantsPath;
            if (!FirebaseABTestConstantsGenerator.TrySave(settings.Firebase, previousConstantsPath, out abError))
            {
                Debug.LogError($"[SdkSettingsManager] Save rejected: {abError}");
                EditorUtility.DisplayDialog("Ошибка A/B тестов", abError, "OK");
                return false;
            }

            if (!Directory.Exists(ResourcesPath))
                Directory.CreateDirectory(ResourcesPath);

            File.WriteAllText(fullPath, json);

            // Новый ассет создаётся сразу там, где его ждут; переносом при переключении модуля
            // занимается ModuleResourceSynchronizer (из UpdateDefineSymbols ниже).
            if (settings.InAppPurchase != null)
            {
                bool iapCompiled = settings.Enabled && settings.InAppPurchase.Enabled
                                   && ModuleDefineManager.IsModuleEnabled(ModuleDefineManager.IAP_DEFINE);
                SubscriptionBannerSettingsStore.Save(settings.InAppPurchase, iapCompiled);
            }

            AssetDatabase.Refresh();

            // Тогглы модулей работают ТОЛЬКО через define symbols (asmdef
            // defineConstraints + NativePluginBuildFilter + EdmDependencyGenerator,
            // хуки внутри UpdateDefineSymbols). Folder-rename механика
            // (ModuleFolderManager) выведена из эксплуатации в Фазе 3 UPM-перехода:
            // в immutable-пакете перемещение папок невозможно.
            ModuleDefineManager.UpdateDefineSymbols(settings);

            AppLovinSettingsSynchronizer.Synchronize();

            SdkDependencyManager.RequestInstall();

            return true;
        }

        public static bool ValidateABTests(FirebaseSettingData settings, out string message) =>
            FirebaseABTestConstantsGenerator.Validate(settings, out message);

        private static List<Runtime.ABTestEntry> CloneABTests(List<Runtime.ABTestEntry> tests)
        {
            if (tests == null) return new List<Runtime.ABTestEntry>();
            return tests.Select(test => test == null ? null : new Runtime.ABTestEntry
            {
                TestName = test.TestName,
                TestId = test.TestId,
                DefaultGroup = test.GetDefaultGroup(),
                GroupNames = test.GroupNames == null ? new List<string>() : new List<string>(test.GroupNames)
            }).ToList();
        }

        internal static Runtime.SdkSettingsData ConvertToRuntimeSettings(SdkSettingsData editorSettings)
        {
            var runtimeSettings = new Runtime.SdkSettingsData
            {
                Enabled = editorSettings.Enabled,
                Adjust = ConvertAdjustSettings(editorSettings.Adjust),
                AppMetrica = ConvertAppMetricaSettings(editorSettings.AppMetrica),
                CrossPromo = ConvertCrossPromoSettings(editorSettings.CrossPromo),
                InAppPurchase = ConvertInAppPurchaseSettings(editorSettings.InAppPurchase),
                Firebase = ConvertFirebaseSettings(editorSettings.Firebase),
                InternetConnection = ConvertInternetConnectionSettings(editorSettings.InternetConnection),
                DebugConsole = ConvertDebugConsoleSettings(editorSettings.DebugConsole),
                Analytics = ConvertAnalyticsSettings(editorSettings.Analytics),
                AppLovin = ConvertAppLovinSettings(editorSettings.AppLovin)
            };

            return runtimeSettings;
        }

        private static Runtime.AdjustSettingData ConvertAdjustSettings(AdjustSettingData editorSettings)
        {
            var adjustEnvironment = editorSettings.Environment == AdjustSettingData.AdjustEnvironment.Production
                ? Runtime.AdjustSettingData.AdjustEnvironment.Production
                : Runtime.AdjustSettingData.AdjustEnvironment.Sandbox;

            return new Runtime.AdjustSettingData
            {
                Enabled = editorSettings.Enabled,
                Key = editorSettings.Key,
                Environment = adjustEnvironment,
                AllowSandboxInRelease = editorSettings.AllowSandboxInRelease
            };
        }

        private static Runtime.AppMetricaSettingData ConvertAppMetricaSettings(AppMetricaSettingData editorSettings)
        {
            return new Runtime.AppMetricaSettingData
            {
                Enabled = editorSettings.Enabled,
                Key = editorSettings.Key
            };
        }

        private static Runtime.CrossPromoSettingData ConvertCrossPromoSettings(CrossPromoSettingData editorSettings)
        {
            return new Runtime.CrossPromoSettingData
            {
                Enabled = editorSettings.Enabled,
                ConfigUrlMigrationVersion = editorSettings.ConfigUrlMigrationVersion,
                ConfigUrl = editorSettings.ConfigUrl,
                // DefaultPromotedAppId всегда дефолтный (пустой) — из настроек убран.
                DefaultPromotedAppId = string.Empty,
                // Video-бэкенд всегда ExoPlayer — выбор из настроек убран.
                VideoBackend = Runtime.VideoPlayerBackend.ExoPlayer
            };
        }

        private static Runtime.InAppPurchaseSettingData ConvertInAppPurchaseSettings(InAppPurchaseSettingData editorSettings)
        {
            var runtimeSettings = new Runtime.InAppPurchaseSettingData
            {
                Enabled = editorSettings.Enabled,
                SubscriptionBannerCloseButtonDelay =
                    Runtime.InAppPurchaseSettingData.NormalizeSubscriptionBannerCloseButtonDelay(
                        editorSettings.SubscriptionBannerCloseButtonDelay)
            };

            foreach (var editorProduct in editorSettings.SubscriptionProducts)
            {
                runtimeSettings.SubscriptionProducts.Add(new Runtime.SubscriptionProduct
                {
                    ProductId = editorProduct.ProductId,
                    DisplayName = editorProduct.DisplayName,
                    TermDays = editorProduct.TermDays,
                    TestTermMinutes = editorProduct.TestTermMinutes,
                    Enabled = editorProduct.Enabled,
                    MiniGameId = string.IsNullOrWhiteSpace(editorProduct.MiniGameId) ? null : editorProduct.MiniGameId.Trim(),
                    PriceUsd = string.IsNullOrWhiteSpace(editorProduct.MiniGameId) ? 0f : Mathf.Max(0f, editorProduct.PriceUsd),
                    TermSku = string.IsNullOrWhiteSpace(editorProduct.TermSku) ? null : editorProduct.TermSku.Trim()
                });
            }

            foreach (var editorProduct in editorSettings.ConsumableProducts)
            {
                runtimeSettings.ConsumableProducts.Add(new Runtime.ConsumableProduct
                {
                    ProductId = editorProduct.ProductId,
                    DisplayName = editorProduct.DisplayName,
                    Enabled = editorProduct.Enabled
                });
            }

            foreach (var editorProduct in editorSettings.NonConsumableProducts)
            {
                runtimeSettings.NonConsumableProducts.Add(new Runtime.NonConsumableProduct
                {
                    ProductId = editorProduct.ProductId,
                    DisplayName = editorProduct.DisplayName,
                    Enabled = editorProduct.Enabled,
                    // Пробелы по краям — опечатка ввода: в рантайм id мини-игры уходит чистым.
                    MiniGameId = string.IsNullOrWhiteSpace(editorProduct.MiniGameId) ? null : editorProduct.MiniGameId.Trim(),
                    PriceUsd = editorProduct.PriceUsd
                });
            }

            return runtimeSettings;
        }

        private static Runtime.AppLovinSettingData ConvertAppLovinSettings(AppLovinSettingData editorSettings)
        {
            editorSettings ??= new AppLovinSettingData();

            return new Runtime.AppLovinSettingData
            {
                Enabled = editorSettings.Enabled,
                SdkKey = editorSettings.SdkKey,
                AdMobAndroidAppId = editorSettings.AdMobAndroidAppId,
                InterstitialAdUnitId = editorSettings.InterstitialAdUnitId,
                RewardedAdUnitId = editorSettings.RewardedAdUnitId,
                BannerAdUnitId = editorSettings.BannerAdUnitId,
                BannerPosition = editorSettings.BannerPosition,
                BannerFallbackDisabled = editorSettings.BannerFallbackDisabled,
                CrossPromoBannerDisabled = editorSettings.CrossPromoBannerDisabled,
                InterstitialAdPlacement = Runtime.AppLovinSettingData.NormalizeAdPlacement(
                    editorSettings.InterstitialAdPlacement, Runtime.AppLovinSettingData.DefaultInterstitialAdPlacement),
                RewardedAdPlacement = Runtime.AppLovinSettingData.NormalizeAdPlacement(
                    editorSettings.RewardedAdPlacement, Runtime.AppLovinSettingData.DefaultRewardedAdPlacement),
                VerboseLogging = editorSettings.VerboseLogging
            };
        }

        private static Runtime.FirebaseSettingData ConvertFirebaseSettings(FirebaseSettingData editorSettings)
        {
            editorSettings ??= new FirebaseSettingData();
            return new Runtime.FirebaseSettingData
            {
                Enabled = editorSettings.Enabled,
                EnableAnalytics = editorSettings.EnableAnalytics,
                EnableCrashlytics = editorSettings.EnableCrashlytics,
                EnableRemoteConfig = editorSettings.EnableRemoteConfig,
                AdjustEnableRemoteConfigKey = Runtime.FirebaseSettingData.NormalizeAdjustEnableRemoteConfigKey(
                    editorSettings.AdjustEnableRemoteConfigKey),
                MonetizationRemoteConfigKey = Runtime.FirebaseSettingData.NormalizeMonetizationRemoteConfigKey(
                    editorSettings.MonetizationRemoteConfigKey),
                RemoteConfigFetchTimeoutSeconds = editorSettings.RemoteConfigFetchTimeoutSeconds > 0
                    ? editorSettings.RemoteConfigFetchTimeoutSeconds : Runtime.FirebaseSettingData.DefaultFetchTimeoutSeconds,
                RemoteConfigMinimumFetchIntervalSeconds = editorSettings.RemoteConfigMinimumFetchIntervalSeconds > 0
                    ? editorSettings.RemoteConfigMinimumFetchIntervalSeconds : Runtime.FirebaseSettingData.DefaultMinimumFetchIntervalSeconds,
                ABTestConstantsPath = FirebaseABTestConstantsGenerator.OutputPath(editorSettings),
                ABTests = CloneABTests(editorSettings.ABTests)
            };
        }

        private static Runtime.InternetConnectionSettingData ConvertInternetConnectionSettings(InternetConnectionSettingData editorSettings)
        {
            return new Runtime.InternetConnectionSettingData
            {
                Enabled = editorSettings.Enabled,
                CheckIntervalSeconds = editorSettings.CheckIntervalSeconds,
                UseHttpProbe = editorSettings.UseHttpProbe,
                ProbeUrl = editorSettings.ProbeUrl,
                ProbeTimeoutSeconds = editorSettings.ProbeTimeoutSeconds,
                PauseGameWhenOffline = editorSettings.PauseGameWhenOffline,
                ShowBanner = editorSettings.ShowBanner,
                BannerMessage = editorSettings.BannerMessage,
                ShowRetryButton = editorSettings.ShowRetryButton,
                RetryButtonLabel = editorSettings.RetryButtonLabel,
                BannerSortingOrder = editorSettings.BannerSortingOrder,
            };
        }

        private static DebugConsoleSettingData ConvertDebugConsoleSettingsToEditor(Runtime.DebugConsoleSettingData runtimeSettings)
        {
            runtimeSettings ??= new Runtime.DebugConsoleSettingData();
            return new DebugConsoleSettingData { Enabled = runtimeSettings.Enabled };
        }

        private static Runtime.DebugConsoleSettingData ConvertDebugConsoleSettings(DebugConsoleSettingData editorSettings)
        {
            return new Runtime.DebugConsoleSettingData { Enabled = editorSettings.Enabled };
        }

        private static AnalyticsSettingData ConvertAnalyticsSettingsToEditor(Runtime.AnalyticsSettingData runtimeSettings)
        {
            runtimeSettings ??= new Runtime.AnalyticsSettingData();

            // None обязан доезжать до окна как None: подстановка Free тут вернула бы
            // «молчаливый дефолт», который вся эта механика и убирает.
            var appType = runtimeSettings.AppType switch
            {
                Runtime.AnalyticsAppType.Free => AnalyticsAppType.Free,
                Runtime.AnalyticsAppType.Paid => AnalyticsAppType.Paid,
                _ => AnalyticsAppType.None
            };

            // Backend/ключ зашиты в SDK: если конфиг пришёл из старой версии с пустыми
            // полями, подставляем дефолт — иначе окно сохранило бы пустоту обратно в JSON.
            return new AnalyticsSettingData
            {
                Enabled = runtimeSettings.Enabled,
                BaseUrl = string.IsNullOrWhiteSpace(runtimeSettings.BaseUrl)
                    ? Runtime.AnalyticsSettingData.DefaultBaseUrl
                    : runtimeSettings.BaseUrl,
                ApiKey = string.IsNullOrWhiteSpace(runtimeSettings.ApiKey)
                    ? Runtime.AnalyticsSettingData.DefaultApiKey
                    : runtimeSettings.ApiKey,
                AppType = appType,
                // Конфиг до 1.0.10 полей не знает — у старых игр ID и штамп пустые.
                ConsoleId = runtimeSettings.ConsoleId ?? string.Empty,
                ConsoleIdBundle = runtimeSettings.ConsoleIdBundle ?? string.Empty
            };
        }

        private static Runtime.AnalyticsSettingData ConvertAnalyticsSettings(AnalyticsSettingData editorSettings)
        {
            editorSettings ??= new AnalyticsSettingData();

            var appType = editorSettings.AppType switch
            {
                AnalyticsAppType.Free => Runtime.AnalyticsAppType.Free,
                AnalyticsAppType.Paid => Runtime.AnalyticsAppType.Paid,
                _ => Runtime.AnalyticsAppType.None
            };

            return new Runtime.AnalyticsSettingData
            {
                Enabled = editorSettings.Enabled,
                BaseUrl = editorSettings.BaseUrl,
                ApiKey = editorSettings.ApiKey,
                AppType = appType,
                // Пробелы вокруг вставленного из админки ID формат не меняют — срезаем их, а не
                // роняем билд. Штамп бандла пишет только окно настроек, здесь он лишь переносится.
                ConsoleId = editorSettings.ConsoleId?.Trim() ?? string.Empty,
                ConsoleIdBundle = editorSettings.ConsoleIdBundle ?? string.Empty
            };
        }
    }
}
