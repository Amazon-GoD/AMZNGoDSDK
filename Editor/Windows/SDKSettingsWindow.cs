using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;
using AMZNGoDSDK.Runtime;

namespace AMZNGoDSDK.Editor
{
    public sealed class SDKSettingsWindow : EditorWindow
    {
        // InstalledStatus у установщиков кэшируется на 2 секунды. После изменений
        // ждём истечения этого кэша; в покое повторных проверок нет.
        private const double StatusRefreshDelaySeconds = 2.1;
        private Dictionary<string, bool> _dependenciesInfo = new();

        private bool _windowEnabled;
        private bool _snapshotReady;
        private bool _snapshotRefreshPending;
        private double _snapshotRefreshAt;
        private string _snapshotError;
        private bool _registryConfigured;
        private bool _appLovinSavedEnabled;
        private bool _hasMax;
        private bool _maxRequiredVersionInstalled;
        private string _maxInstalledStatus = "Проверка установки MAX…";
        private string _maxVersionText = "Проверка версии…";
        private string _replaceMaxText = "Заменить AppLovin";
        private string _installAdaptersText = "Install Adapters";
        private string _pinnedAdaptersText;
        private string _adapterPolicyText;
        private bool _hasFirebase;
        private bool _firebaseRequiredVersionInstalled;
        private string _firebaseInstalledStatus = "Проверка установки Firebase…";

        private bool _lastAppLovinBusy;
        private bool _lastFirebaseBusy;
        private bool _lastDependenciesBusy;
        private bool _lastDependencyInstallerBusy;
        private bool _lastEditorBusy;
        private string _lastAppLovinStatus;
        private string _lastFirebaseStatus;
        private string _lastDependenciesStatus;
        private int _lastApkBuildRevision = -1;

        private static GUIStyle _moduleDescriptionStyle;

        private Vector2 _settingsScrollPosition;
        private Vector2 _dependenciesScrollPosition;
        [SerializeField] private SdkSettingsData _currentSettings;

        [MenuItem("AMZN GoD/SDK Settings", false, 0)]
        public static void ShowWindow()
        {
            var window = GetWindow<SDKSettingsWindow>("AMZN GoD SDK Settings");
            window.minSize = new Vector2(400, 600);
            window._currentSettings ??= SdkSettingsManager.LoadSettings();
        }
        
        //[MenuItem("AMZN GoD/Settings/Open SDK Settings", false, 0)]
        public static void ShowWindowAlt()
        {
            ShowWindow();
        }

        // Сериализация сохраняет несохранённые настройки при reload после установки SDK.
        // Впервые открытое окно получает конфиг с диска.
        private void OnEnable()
        {
            _currentSettings ??= SdkSettingsManager.LoadSettings();
            SdkSettingsManager.MigrateConfigUrl(_currentSettings);
            _windowEnabled = true;
            _snapshotReady = false;
            _snapshotError = null;
            _snapshotRefreshPending = true;
            _snapshotRefreshAt = EditorApplication.timeSinceStartup;
            EditorApplication.update += UpdateStatus;
            EditorApplication.projectChanged += OnProjectChanged;
            Undo.undoRedoPerformed += Repaint;
            UnityEditor.PackageManager.Events.registeredPackages += OnRegisteredPackages;
            ReadLiveState();

            if (!IsRefreshBlocked) RefreshSnapshot();
            // Единственная повторная проверка при открытии: первый снимок мог
            // получить ещё актуальный по TTL кэш другого окна/установщика.
            _snapshotRefreshPending = true;
            _snapshotRefreshAt = EditorApplication.timeSinceStartup + StatusRefreshDelaySeconds;
        }

        private void OnDisable()
        {
            _windowEnabled = false;
            _snapshotRefreshPending = false;
            EditorApplication.update -= UpdateStatus;
            EditorApplication.projectChanged -= OnProjectChanged;
            Undo.undoRedoPerformed -= Repaint;
            UnityEditor.PackageManager.Events.registeredPackages -= OnRegisteredPackages;
        }

        private void OnFocus() => InvalidateStatus();

        private void OnProjectChanged() => InvalidateStatus();

        private void OnRegisteredPackages(PackageRegistrationEventArgs args) => InvalidateStatus();

        private void InvalidateStatus()
        {
            if (!_windowEnabled) return;
            bool changed = _snapshotReady || _snapshotError != null;
            _snapshotReady = false;
            _snapshotError = null;
            _snapshotRefreshPending = true;
            _snapshotRefreshAt = EditorApplication.timeSinceStartup + StatusRefreshDelaySeconds;
            if (changed) Repaint();
        }

        private static bool IsEditorBusy => EditorApplication.isCompiling ||
            EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode;

        private static bool IsRefreshBlocked => IsEditorBusy || AppLovinPackageInstaller.IsBusy ||
            FirebasePackageInstaller.IsBusy || SdkDependencyManager.IsBusy || DependencyInstaller.IsBusy;

        private bool WasInstallerBusy => _lastAppLovinBusy || _lastFirebaseBusy ||
            _lastDependenciesBusy || _lastDependencyInstallerBusy;

        private void UpdateStatus()
        {
            if (!_windowEnabled) return;
            bool wasBusy = WasInstallerBusy;
            bool liveStateChanged = ReadLiveState();
            if (wasBusy && !WasInstallerBusy) InvalidateStatus();
            if (liveStateChanged) Repaint();
            if (_lastApkBuildRevision != OneClickAndroidBuild.Revision)
            {
                _lastApkBuildRevision = OneClickAndroidBuild.Revision;
                Repaint();
            }

            if (IsRefreshBlocked) return;
            double now = EditorApplication.timeSinceStartup;
            if (_snapshotRefreshPending && now >= _snapshotRefreshAt) RefreshSnapshot();
        }

        private bool ReadLiveState()
        {
            bool appLovinBusy = AppLovinPackageInstaller.IsBusy;
            bool firebaseBusy = FirebasePackageInstaller.IsBusy;
            bool dependenciesBusy = SdkDependencyManager.IsBusy;
            bool dependencyInstallerBusy = DependencyInstaller.IsBusy;
            bool editorBusy = IsEditorBusy;
            string appLovinStatus = AppLovinPackageInstaller.Status;
            string firebaseStatus = FirebasePackageInstaller.Status;
            string dependenciesStatus = SdkDependencyManager.Status;
            bool changed = appLovinBusy != _lastAppLovinBusy || firebaseBusy != _lastFirebaseBusy ||
                dependenciesBusy != _lastDependenciesBusy || dependencyInstallerBusy != _lastDependencyInstallerBusy ||
                editorBusy != _lastEditorBusy || appLovinStatus != _lastAppLovinStatus ||
                firebaseStatus != _lastFirebaseStatus || dependenciesStatus != _lastDependenciesStatus;
            _lastAppLovinBusy = appLovinBusy;
            _lastFirebaseBusy = firebaseBusy;
            _lastDependenciesBusy = dependenciesBusy;
            _lastDependencyInstallerBusy = dependencyInstallerBusy;
            _lastEditorBusy = editorBusy;
            _lastAppLovinStatus = appLovinStatus;
            _lastFirebaseStatus = firebaseStatus;
            _lastDependenciesStatus = dependenciesStatus;
            return changed;
        }

        private void RefreshSnapshot()
        {
            _snapshotRefreshPending = false;
            try
            {
                bool registryConfigured = AppLovinPackageInstaller.IsRegistryConfigured();
                bool appLovinSavedEnabled = AppLovinPackageInstaller.IsModuleEnabledInSavedSettings;
                string maxInstalledStatus = AppLovinPackageInstaller.InstalledStatus;
                bool hasMax = AppLovinPackageInstaller.HasInstalledPlugin;
                bool maxRequiredVersionInstalled = AppLovinPackageInstaller.IsRequiredVersionInstalled;
                string firebaseInstalledStatus = FirebasePackageInstaller.InstalledStatus;
                bool hasFirebase = FirebasePackageInstaller.HasInstallation;
                bool firebaseRequiredVersionInstalled = FirebasePackageInstaller.IsRequiredVersionInstalled;
                var dependenciesInfo = DependencyInstaller.GetRegisteredDependenciesInstallInfo();
                var allowedAdapters = AppLovinPackageInstaller.AllowedAdapterPackageIds();
                var blockedNetworks = AppLovinPackageInstaller.BlockedNetworkNames();
                var pinnedAdapters = AppLovinPackageInstaller.PinnedSpecsIn(allowedAdapters);
                bool hasPin = AppLovinPackageInstaller.Pins.TryGetValue(
                    AppLovinPackageInstaller.MaxPluginPackageId, out var maxPin);
                string maxVersionText = hasPin ? maxPin + " (закреплена)" : "latest";
                string replaceMaxText = "Заменить AppLovin на " + maxPin;
                string installAdaptersText = $"Install Adapters ({allowedAdapters.Count})";
                string pinnedAdaptersText = pinnedAdapters.Count == 0 ? null :
                    "Проверенный набор адаптеров: Android minSdk 24, compileSdk 36. " +
                    "Unity 2022.3 использует отдельные инструменты Gradle 8.13 и JDK 17:\n" +
                    string.Join("\n", pinnedAdapters);
                string adapterPolicyText = "Плагин и адаптеры ставятся из scoped registry AppLovin " +
                    "(" + AppLovinPackageInstaller.RegistryUrl + "), Integration Manager для этого не нужен.\n\n" +
                    "Исключены по стоп-листу: " +
                    (blockedNetworks.Count == 0 ? "—" : string.Join(", ", blockedNetworks)) +
                    ". Тот же список проверяется перед каждым билдом (ForbiddenAdNetworks).";

                bool changed = !_snapshotReady || _snapshotError != null ||
                    registryConfigured != _registryConfigured || appLovinSavedEnabled != _appLovinSavedEnabled ||
                    hasMax != _hasMax || maxRequiredVersionInstalled != _maxRequiredVersionInstalled ||
                    maxInstalledStatus != _maxInstalledStatus || maxVersionText != _maxVersionText ||
                    replaceMaxText != _replaceMaxText || installAdaptersText != _installAdaptersText ||
                    pinnedAdaptersText != _pinnedAdaptersText || adapterPolicyText != _adapterPolicyText ||
                    hasFirebase != _hasFirebase || firebaseRequiredVersionInstalled != _firebaseRequiredVersionInstalled ||
                    firebaseInstalledStatus != _firebaseInstalledStatus || dependenciesInfo.Count != _dependenciesInfo.Count;
                if (!changed)
                {
                    foreach (var dependency in dependenciesInfo)
                    {
                        if (!_dependenciesInfo.TryGetValue(dependency.Key, out bool installed) || installed != dependency.Value)
                        {
                            changed = true;
                            break;
                        }
                    }
                }
                _registryConfigured = registryConfigured;
                _appLovinSavedEnabled = appLovinSavedEnabled;
                _hasMax = hasMax;
                _maxRequiredVersionInstalled = maxRequiredVersionInstalled;
                _maxInstalledStatus = maxInstalledStatus;
                _maxVersionText = maxVersionText;
                _replaceMaxText = replaceMaxText;
                _installAdaptersText = installAdaptersText;
                _pinnedAdaptersText = pinnedAdaptersText;
                _adapterPolicyText = adapterPolicyText;
                _hasFirebase = hasFirebase;
                _firebaseRequiredVersionInstalled = firebaseRequiredVersionInstalled;
                _firebaseInstalledStatus = firebaseInstalledStatus;
                _dependenciesInfo = dependenciesInfo;
                _snapshotError = null;
                _snapshotReady = true;
                if (changed) Repaint();
            }
            catch (Exception ex)
            {
                string error = "Не удалось обновить состояние пакетов SDK: " + ex.Message;
                bool changed = _snapshotReady || error != _snapshotError;
                _snapshotReady = false;
                _snapshotError = error;
                if (changed) Repaint();
            }
        }

        /// <summary>
        /// Перечитывает конфиг во всех открытых окнах настроек. Нужен, когда конфиг правится
        /// в обход окна — например при сбросе App Type на старте редактора
        /// (<see cref="AnalyticsAppTypeSessionReset"/>): иначе окно показывало бы старый тип
        /// и по Save Settings вернуло бы его обратно в конфиг.
        /// </summary>
        public static void ReloadOpenWindows()
        {
            foreach (var window in Resources.FindObjectsOfTypeAll<SDKSettingsWindow>())
            {
                window._currentSettings = SdkSettingsManager.LoadSettings();
                window.InvalidateStatus();
                window.Repaint();
            }
        }
        
        private void OnGUI()
        {
            _settingsScrollPosition = EditorGUILayout.BeginScrollView(_settingsScrollPosition);
            GUILayout.Space(10);

            if (!_snapshotReady)
                EditorGUILayout.HelpBox(_snapshotError ?? "Обновление состояния пакетов SDK…",
                    _snapshotError == null ? MessageType.Info : MessageType.Error);

            _currentSettings.Enabled = EditorGUILayout.Toggle("SDK Enabled:", _currentSettings.Enabled);

            GUILayout.Space(5);
            
            // Conditional Compilation Info
            EditorGUILayout.HelpBox(
                "💡 Conditional Compilation: Disabled modules are excluded from builds using define symbols. " +
                "This reduces build size and compilation time. Click 'Module Status' to see active modules.",
                MessageType.Info);

            GUILayout.Space(10);

            GUILayout.Label("SDK Module Settings:", EditorStyles.boldLabel);

            DrawInternetConnectionSettings();
            DrawCrossPromoSettings();
            DrawAppLovinSettings();
            DrawAppMetricaSettings();
            DrawFirebaseSettings();
            DrawAdjustSettings();
            DrawAnalyticsSettings();
            DrawInAppPurchaseSettings();
            DrawDebugConsoleSettings();

            EditorGUILayout.BeginHorizontal();
            
            if (GUILayout.Button("Save Settings", GUILayout.Height(30)))
            {
                if (!SdkSettingsManager.ValidateInAppPurchaseProductIds(_currentSettings.InAppPurchase, out var message))
                {
                    EditorUtility.DisplayDialog("Ошибка", message, "OK");
                }
                else if (!SdkSettingsManager.ValidateABTests(_currentSettings.Firebase, out var abMessage))
                {
                    EditorUtility.DisplayDialog("Ошибка A/B тестов", abMessage, "OK");
                }
                else
                {
                    if (SdkSettingsManager.SaveSettings(_currentSettings))
                    {
                        InvalidateStatus();
                        EditorUtility.DisplayDialog("Success", 
                            "Settings saved successfully!\n\n" +
                            "Define symbols have been updated for conditional compilation.\n" +
                            "Unity will recompile scripts automatically.", 
                            "OK");
                    }
                }
            }
            
            if (GUILayout.Button("Module Status", GUILayout.Height(30), GUILayout.Width(120)))
            {
                ModuleStatusWindow.ShowWindow();
            }
            
            EditorGUILayout.EndHorizontal();

            GUILayout.Space(10);

            // Dependencies section
            GUILayout.Label("Required External Dependencies:", EditorStyles.boldLabel);
#if UNITY_ANDROID
            if (GUILayout.Button("Состояние инструментов Android"))
                AndroidToolchainWindow.ShowWindow();
#endif

            _dependenciesScrollPosition = EditorGUILayout.BeginScrollView(_dependenciesScrollPosition, GUILayout.Height(200));

            foreach (var dependency in _dependenciesInfo)
            {
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);

                bool isInstalled = dependency.Value;
                EditorGUILayout.LabelField($"{dependency.Key}: {(isInstalled ? "installed" : "missing")}", EditorStyles.boldLabel);
                
                EditorGUILayout.EndVertical();
                GUILayout.Space(5);
            }

            EditorGUILayout.EndScrollView();

            GUILayout.Space(20);

            EditorGUILayout.HelpBox(
                "Зависимости включённых модулей и инструменты Android подготавливаются автоматически. " +
                "Для первой установки нужен интернет.\n\n" + SdkDependencyManager.Status,
                MessageType.Info);

            using (new EditorGUI.DisabledScope(SdkDependencyManager.IsBusy || AppLovinPackageInstaller.IsBusy || FirebasePackageInstaller.IsBusy))
            {
                if (GUILayout.Button("Проверить / повторить установку зависимостей"))
                    SdkDependencyManager.Retry();
            }

            DrawApkBuildSection();

            GUILayout.Space(10);
            EditorGUILayout.EndScrollView();
        }

        private void DrawApkBuildSection()
        {
            GUILayout.Space(20);
            GUILayout.Label("Сборка APK (debug-подпись):", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "Сохраняет настройки SDK и проходит весь чек-лист: проверка проекта, App Type, переключение на Android, " +
                "установка зависимостей и инструментов Android, EDM Force Resolve, проверка настроек и сборка APK " +
                "в Builds/Android. Подпись — debug keystore Unity: такой APK только для тестов, не для загрузки в стор.",
                MessageType.Info);

            bool active = OneClickAndroidBuild.IsActive;
            using (new EditorGUI.DisabledScope(active))
            {
                OneClickAndroidBuild.DevelopmentPreference =
                    EditorGUILayout.Toggle("Development Build", OneClickAndroidBuild.DevelopmentPreference);
            }

            EditorGUILayout.BeginHorizontal();
            using (new EditorGUI.DisabledScope(active || BuildPipeline.isBuildingPlayer || IsEditorBusy))
            {
                // Dialogs and SaveSettings run after OnGUI: a modal window inside a layout group breaks the layout.
                if (GUILayout.Button("Сохранить и собрать APK", GUILayout.Height(30)))
                    EditorApplication.delayCall += StartApkBuild;
            }

            if (active && GUILayout.Button("Отменить", GUILayout.Height(30), GUILayout.Width(120)))
                OneClickAndroidBuild.Cancel();
            EditorGUILayout.EndHorizontal();

            if (!OneClickAndroidBuild.HasReport)
                return;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            for (int step = 0; step < OneClickAndroidBuild.StepCount; step++)
            {
                var status = OneClickAndroidBuild.GetStatus(step);
                string marker = status switch
                {
                    OneClickAndroidBuild.StepStatus.Done => "[OK]",
                    OneClickAndroidBuild.StepStatus.Running => "[..]",
                    OneClickAndroidBuild.StepStatus.Failed => "[X]",
                    _ => "[  ]"
                };
                EditorGUILayout.LabelField(marker + "  " + OneClickAndroidBuild.StepTitles[step],
                    status == OneClickAndroidBuild.StepStatus.Running ? EditorStyles.boldLabel : EditorStyles.label);

                string message = OneClickAndroidBuild.GetMessage(step);
                if (string.IsNullOrEmpty(message))
                    continue;
                if (status == OneClickAndroidBuild.StepStatus.Failed)
                    EditorGUILayout.HelpBox(message, MessageType.Error);
                else
                    EditorGUILayout.LabelField(message, EditorStyles.wordWrappedMiniLabel);
            }
            EditorGUILayout.EndVertical();

            const int maxShownErrors = 10;
            var errors = OneClickAndroidBuild.Errors;
            for (int i = 0; i < errors.Count && i < maxShownErrors; i++)
                EditorGUILayout.HelpBox(errors[i], MessageType.Error);
            if (errors.Count > maxShownErrors)
                EditorGUILayout.HelpBox("…и ещё " + (errors.Count - maxShownErrors) + ". Полный список в Console.", MessageType.Error);

            foreach (string warning in OneClickAndroidBuild.Warnings)
                EditorGUILayout.HelpBox(warning, MessageType.Warning);

            if (!OneClickAndroidBuild.Finished)
                return;

            if (OneClickAndroidBuild.Succeeded)
            {
                EditorGUILayout.HelpBox(
                    "APK собран за " + OneClickAndroidBuild.FormatDuration(OneClickAndroidBuild.DurationSeconds) + ":\n" +
                    OneClickAndroidBuild.ArtifactPath + "\n" +
                    (OneClickAndroidBuild.ArtifactSize / (1024f * 1024f)).ToString("0.0") + " MB",
                    MessageType.Info);
                if (GUILayout.Button("Показать в проводнике"))
                    EditorUtility.RevealInFinder(OneClickAndroidBuild.ArtifactPath);
            }
            else
            {
                EditorGUILayout.LabelField(
                    "Остановлено через " + OneClickAndroidBuild.FormatDuration(OneClickAndroidBuild.DurationSeconds) + ".",
                    EditorStyles.miniLabel);
            }
        }

        private void StartApkBuild()
        {
            // delayCall may fire after the window was closed.
            if (this == null || _currentSettings == null)
                return;

            if (_currentSettings.Enabled && _currentSettings.Analytics != null && _currentSettings.Analytics.Enabled &&
                _currentSettings.Analytics.AppType == AnalyticsAppType.None)
            {
                int choice = EditorUtility.DisplayDialogComplex(
                    "App Type",
                    "Для сборки нужен App Type модуля Analytics. Он сбрасывается при каждом запуске Unity Editor.\n\n" +
                    "Какой тип у этой сборки?",
                    "Free", "Отмена", "Paid");
                if (choice == 1)
                    return;
                _currentSettings.Analytics.AppType = choice == 0 ? AnalyticsAppType.Free : AnalyticsAppType.Paid;
            }

            if (!SdkSettingsManager.ValidateInAppPurchaseProductIds(_currentSettings.InAppPurchase, out var iapMessage))
            {
                EditorUtility.DisplayDialog("Сборка не запущена", iapMessage, "OK");
                return;
            }

            if (!SdkSettingsManager.ValidateABTests(_currentSettings.Firebase, out var abMessage))
            {
                EditorUtility.DisplayDialog("Сборка не запущена", abMessage, "OK");
                return;
            }

            // The build reads the config from disk, so unsaved window edits must be saved first.
            if (!SdkSettingsManager.SaveSettings(_currentSettings))
            {
                EditorUtility.DisplayDialog("Сборка не запущена", "Настройки SDK не сохранены. Подробности в Console.", "OK");
                return;
            }

            InvalidateStatus();

            var options = new OneClickAndroidBuild.Options { Development = OneClickAndroidBuild.DevelopmentPreference };
            if (!OneClickAndroidBuild.Start(options, out string error))
                EditorUtility.DisplayDialog("Сборка не запущена", error, "OK");
        }

        private void DrawInternetConnectionSettings()
        {
            _currentSettings.InternetConnection.Enabled = DrawModuleSection(
                "Internet Connection",
                "Контроль подключения: задержка запуска SDK, пауза игры и баннер при потере сети.",
                _currentSettings.InternetConnection.Enabled,
                () =>
                {
                    _currentSettings.InternetConnection.CheckIntervalSeconds = Mathf.Max(
                        1f, EditorGUILayout.FloatField("Check Interval (sec)", _currentSettings.InternetConnection.CheckIntervalSeconds));
                    _currentSettings.InternetConnection.UseHttpProbe = EditorGUILayout
                        .Toggle("Use HTTP probe", _currentSettings.InternetConnection.UseHttpProbe);

                    if (_currentSettings.InternetConnection.UseHttpProbe)
                    {
                        EditorGUI.indentLevel++;
                        _currentSettings.InternetConnection.ProbeUrl = EditorGUILayout
                            .TextField("Probe URL", _currentSettings.InternetConnection.ProbeUrl);
                        _currentSettings.InternetConnection.ProbeTimeoutSeconds = Mathf.Max(
                            1f, EditorGUILayout.FloatField("Probe Timeout (sec)", _currentSettings.InternetConnection.ProbeTimeoutSeconds));
                        EditorGUI.indentLevel--;
                    }

                    _currentSettings.InternetConnection.PauseGameWhenOffline = EditorGUILayout
                        .Toggle("Pause game when offline", _currentSettings.InternetConnection.PauseGameWhenOffline);
                    _currentSettings.InternetConnection.ShowBanner = EditorGUILayout
                        .Toggle("Show built-in banner", _currentSettings.InternetConnection.ShowBanner);

                    if (_currentSettings.InternetConnection.ShowBanner)
                    {
                        EditorGUI.indentLevel++;
                        _currentSettings.InternetConnection.BannerMessage = EditorGUILayout
                            .TextField("Banner Message", _currentSettings.InternetConnection.BannerMessage);
                        _currentSettings.InternetConnection.ShowRetryButton = EditorGUILayout
                            .Toggle("Show retry button", _currentSettings.InternetConnection.ShowRetryButton);

                        if (_currentSettings.InternetConnection.ShowRetryButton)
                        {
                            _currentSettings.InternetConnection.RetryButtonLabel = EditorGUILayout
                                .TextField("Retry Button Label", _currentSettings.InternetConnection.RetryButtonLabel);
                        }

                        _currentSettings.InternetConnection.BannerSortingOrder = EditorGUILayout
                            .IntField("Banner Sorting Order", _currentSettings.InternetConnection.BannerSortingOrder);
                        EditorGUI.indentLevel--;
                    }
                });
        }

        private void DrawCrossPromoSettings()
        {
            _currentSettings.CrossPromo.Enabled = DrawModuleSection(
                "Cross Promo",
                "Видео кросс-промо с гибкой конфигурацией. Трекинг impression/click делегируется в Analytics-модуль.",
                _currentSettings.CrossPromo.Enabled,
                () =>
                {
                    _currentSettings.CrossPromo.ConfigUrl = EditorGUILayout
                        .TextField(new GUIContent("Config URL",
                            "URL мастер JSON со списком Packages (PackageName → ConfigUrl) или прямого JSON с креативами."),
                            _currentSettings.CrossPromo.ConfigUrl);
                    EditorGUILayout.HelpBox(
                        "Для всех игр можно указать один мастер JSON. SDK найдёт в Packages свой PackageName " +
                        "и загрузит креативы по его ConfigUrl. Изменения подхватываются при следующем запуске игры. " +
                        "Прямая ссылка на JSON с креативами также поддерживается.",
                        MessageType.Info);

                    // Video-бэкенд всегда ExoPlayer — выбор из настроек убран (UnityVideoPlayer
                    // больше не предлагается). Значение форсится при сохранении настроек.
                    _currentSettings.CrossPromo.VideoBackend = Runtime.VideoPlayerBackend.ExoPlayer;

                    GUILayout.Space(10);
                    EditorGUILayout.LabelField("Video Player", EditorStyles.miniBoldLabel);
                    using (new EditorGUI.DisabledScope(true))
                    {
                        EditorGUILayout.LabelField(
                            new GUIContent("Video Backend",
                                "Всегда ExoPlayer (Android-only, нативный оверлей на Google ExoPlayer 2.19.1). Выбор бэкенда убран из настроек."),
                            new GUIContent("ExoPlayer (Android)"));
                    }
                });
        }
        
        private void DrawAppLovinSettings()
        {
            _currentSettings.AppLovin.Enabled = DrawModuleSection(
                "AppLovin MAX",
                "Медиация AppLovin. Включается автоматически, когда кросс-промо исчерпало cap'ы всех креативов.",
                _currentSettings.AppLovin.Enabled,
                () =>
                {
                    _currentSettings.AppLovin.SdkKey = EditorGUILayout
                        .TextField(new GUIContent("SDK Key",
                            "Непустой ключ автоматически переносится в MAX Integration Manager при сохранении и перед сборкой. " +
                            "Если пусто, используется ключ из Integration Manager."),
                            _currentSettings.AppLovin.SdkKey);

                    _currentSettings.AppLovin.AdMobAndroidAppId = EditorGUILayout
                        .TextField(new GUIContent("AdMob Android App ID",
                            "App ID приложения AdMob в формате ca-app-pub-XXXXXXXXXXXXXXXX~XXXXXXXXXX, не Ad Unit ID. " +
                            "Непустой ID переносится в MAX при сохранении и перед сборкой. " +
                            "Если пусто, используется App ID из MAX Integration Manager."),
                            _currentSettings.AppLovin.AdMobAndroidAppId);

                    _currentSettings.AppLovin.InterstitialAdUnitId = EditorGUILayout
                        .TextField("Interstitial Ad Unit", _currentSettings.AppLovin.InterstitialAdUnitId);

                    _currentSettings.AppLovin.RewardedAdUnitId = EditorGUILayout
                        .TextField("Rewarded Ad Unit", _currentSettings.AppLovin.RewardedAdUnitId);

                    _currentSettings.AppLovin.BannerAdUnitId = EditorGUILayout
                        .TextField(new GUIContent("Banner Ad Unit",
                            "Баннер MAX после исчерпания всех капов JSON-рекламы. Если пусто, остаётся баннер кросс-промо."),
                            _currentSettings.AppLovin.BannerAdUnitId);

                    _currentSettings.AppLovin.BannerPosition = (Runtime.AppLovinBannerPosition)EditorGUILayout
                        .EnumPopup(new GUIContent("Banner Position",
                            "Позиция нативного баннера MAX на экране. Баннер кросс-промо остаётся там, где стоит его RectTransform. " +
                            "В рантайме меняется через AmznGoDSDKCore.Instance.SetAppLovinBannerPosition."),
                            _currentSettings.AppLovin.BannerPosition);

                    GUILayout.Space(6);
                    EditorGUILayout.LabelField("Banner Sources", EditorStyles.miniBoldLabel);

                    _currentSettings.AppLovin.CrossPromoBannerDisabled = !EditorGUILayout
                        .Toggle(new GUIContent("Cross-Promo Banner",
                            "Показывать в слоте баннера креатив кросс-промо. Если выключено, баннер MAX показывается сразу, " +
                            "без ожидания капов. В рантайме меняется через " +
                            "AmznGoDSDKCore.Instance.SetBannerProviderEnabled(BannerProvider.CrossPromo, ...)."),
                            !_currentSettings.AppLovin.CrossPromoBannerDisabled);

                    _currentSettings.AppLovin.BannerFallbackDisabled = !EditorGUILayout
                        .Toggle(new GUIContent("AppLovin Banner",
                            "Показывать в слоте баннера баннер MAX: после исчерпания капов кросс-промо либо сразу, " +
                            "если баннер кросс-промо выключен. Если выключено, остаётся баннер кросс-промо. " +
                            "В рантайме меняется через AmznGoDSDKCore.Instance.SetBannerProviderEnabled(BannerProvider.AppLovin, ...)."),
                            !_currentSettings.AppLovin.BannerFallbackDisabled);

                    bool crossPromoBannerOn = !_currentSettings.AppLovin.CrossPromoBannerDisabled;
                    bool appLovinBannerOn = !_currentSettings.AppLovin.BannerFallbackDisabled;
                    if (crossPromoBannerOn && appLovinBannerOn)
                        EditorGUILayout.HelpBox("Сначала баннер кросс-промо, после исчерпания капов — баннер MAX.", MessageType.None);
                    else if (crossPromoBannerOn)
                        EditorGUILayout.HelpBox("Только баннер кросс-промо, MAX в слоте баннера не используется.", MessageType.None);
                    else if (!appLovinBannerOn)
                        EditorGUILayout.HelpBox("Оба источника выключены: слот баннера останется пустым.", MessageType.Warning);
                    else if (string.IsNullOrWhiteSpace(_currentSettings.AppLovin.BannerAdUnitId))
                        EditorGUILayout.HelpBox("Баннер кросс-промо выключен, но Banner Ad Unit пуст: слот баннера останется пустым.", MessageType.Warning);
                    else
                        EditorGUILayout.HelpBox("Баннер MAX показывается сразу, баннер кросс-промо не используется.", MessageType.None);

                    GUILayout.Space(6);
                    EditorGUILayout.LabelField("MAX Placements", EditorStyles.miniBoldLabel);
                    _currentSettings.AppLovin.InterstitialAdPlacement = EditorGUILayout
                        .TextField("Interstitial Placement", _currentSettings.AppLovin.InterstitialAdPlacement);
                    _currentSettings.AppLovin.RewardedAdPlacement = EditorGUILayout
                        .TextField("Rewarded Placement", _currentSettings.AppLovin.RewardedAdPlacement);
                    EditorGUILayout.HelpBox(
                        "Названия передаются только в MAX. В событиях SDK placement всегда 'interstitial' или 'rewarded'. " +
                        "Если поле пустое, для MAX используется " +
                        $"'{Runtime.AppLovinSettingData.DefaultInterstitialAdPlacement}' для interstitial и " +
                        $"'{Runtime.AppLovinSettingData.DefaultRewardedAdPlacement}' для rewarded.", MessageType.None);

                    _currentSettings.AppLovin.VerboseLogging = EditorGUILayout
                        .Toggle(new GUIContent("Verbose Logging",
                            "Подробный лог MAX. В релизных сборках держать выключенным."),
                            _currentSettings.AppLovin.VerboseLogging);

                    GUILayout.Space(10);
                    EditorGUILayout.LabelField("Установка пакетов", EditorStyles.miniBoldLabel);

                    EditorGUILayout.LabelField(
                        "Scoped registry",
                        _registryConfigured ? "прописан в Packages/manifest.json" : "не прописан");

                    EditorGUILayout.LabelField("Версия плагина", _maxVersionText);

                    EditorGUILayout.HelpBox(_maxInstalledStatus, MessageType.None);
                    if (_snapshotReady && !_appLovinSavedEnabled)
                        EditorGUILayout.HelpBox("Сохраните настройки с включёнными SDK и AppLovin перед установкой или заменой пакетов.", MessageType.Info);
                    using (new EditorGUI.DisabledScope(!_snapshotReady || !_appLovinSavedEnabled || AppLovinPackageInstaller.IsBusy || FirebasePackageInstaller.IsBusy ||
                               EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode))
                    {
                        using (new EditorGUI.DisabledScope(_hasMax))
                            if (GUILayout.Button("Install MAX Plugin"))
                                AppLovinPackageInstaller.InstallMaxPluginMenu();
                        using (new EditorGUI.DisabledScope(!_hasMax || _maxRequiredVersionInstalled))
                            if (GUILayout.Button(_replaceMaxText))
                                AppLovinPackageInstaller.ReplaceMaxPluginMenu();
                        using (new EditorGUI.DisabledScope(!_hasMax))
                            if (GUILayout.Button(_installAdaptersText))
                                AppLovinPackageInstaller.InstallAllowedAdaptersMenu();
                    }
                    if (!string.IsNullOrEmpty(AppLovinPackageInstaller.Status))
                        EditorGUILayout.HelpBox(AppLovinPackageInstaller.Status, MessageType.None);

                    EditorGUILayout.HelpBox(AppLovinPackageInstaller.ObsoleteAdaptersNotice, MessageType.Info);
                    if (!string.IsNullOrEmpty(_pinnedAdaptersText))
                    {
                        GUILayout.Space(4);
                        EditorGUILayout.HelpBox(_pinnedAdaptersText, MessageType.None);
                    }

                    if (!string.IsNullOrEmpty(_adapterPolicyText))
                    {
                        GUILayout.Space(6);
                        EditorGUILayout.HelpBox(_adapterPolicyText, MessageType.Info);
                    }
                });
        }

        private void DrawAppMetricaSettings()
        {
            _currentSettings.AppMetrica.Enabled = DrawModuleSection(
                "AppMetrica",
                "Сбор аналитики и событиеохранилище через AppMetrica Analytics.",
                _currentSettings.AppMetrica.Enabled,
                () =>
                {
                    _currentSettings.AppMetrica.Key = EditorGUILayout
                        .TextField("Key", _currentSettings.AppMetrica.Key);
                });
        }
        
        private void DrawFirebaseSettings()
        {
            _currentSettings.Firebase.Enabled = DrawModuleSection(
                "Firebase",
                "Firebase Analytics, Crashlytics и A/B-тесты через Remote Config.",
                _currentSettings.Firebase.Enabled,
                () =>
                {
                    _currentSettings.Firebase.EnableAnalytics = EditorGUILayout
                        .Toggle("Enable Analytics", _currentSettings.Firebase.EnableAnalytics);
                    _currentSettings.Firebase.EnableCrashlytics = EditorGUILayout
                        .Toggle("Enable Crashlytics", _currentSettings.Firebase.EnableCrashlytics);
                    _currentSettings.Firebase.EnableRemoteConfig = EditorGUILayout
                        .Toggle(new GUIContent("Enable Remote Config",
                            "Включён по умолчанию для новых установок SDK. Встроенный флаг с именем из Adjust Remote Config Key проверяется до запуска Adjust без ручного добавления A/B-теста."),
                            _currentSettings.Firebase.EnableRemoteConfig);
                    _currentSettings.Firebase.AdjustEnableRemoteConfigKey = EditorGUILayout
                        .TextField(new GUIContent("Adjust Remote Config Key",
                            "Имя параметра Firebase Remote Config для включения Adjust. Пустое значение использует adjust_enable. " +
                            "1–100 символов: латиница, цифры, '_'; первый символ — буква или '_'."),
                            _currentSettings.Firebase.AdjustEnableRemoteConfigKey);
                    _currentSettings.Firebase.MonetizationRemoteConfigKey = EditorGUILayout
                        .TextField(new GUIContent("Monetization Remote Config Key",
                            "Имя параметра Firebase Remote Config, который разом выключает рекламу (видео, rewarded, баннеры кросс-промо и MAX) " +
                            "и подписки (баннеры ShowSubBanner и покупку). Значения: true / false; без параметра в консоли всё включено. " +
                            "Пустое поле использует monetization_enable. 1–100 символов: латиница, цифры, '_'; первый символ — буква или '_'."),
                            _currentSettings.Firebase.MonetizationRemoteConfigKey);
                    using (new EditorGUI.DisabledScope(!_currentSettings.Firebase.EnableRemoteConfig))
                    {
                        var firebase = _currentSettings.Firebase;
                        firebase.RemoteConfigFetchTimeoutSeconds = Mathf.Max(1, EditorGUILayout.IntField(
                            "Fetch timeout (seconds)", firebase.RemoteConfigFetchTimeoutSeconds > 0
                                ? firebase.RemoteConfigFetchTimeoutSeconds : FirebaseSettingData.DefaultFetchTimeoutSeconds));
                        firebase.RemoteConfigMinimumFetchIntervalSeconds = Mathf.Max(1, EditorGUILayout.IntField(
                            new GUIContent("Fetch interval (seconds)",
                                "SDK запрашивает Remote Config при каждом запуске игры независимо от этого интервала. " +
                                "Интервал действует для запросов, которые делает сама игра."), firebase.RemoteConfigMinimumFetchIntervalSeconds > 0
                                ? firebase.RemoteConfigMinimumFetchIntervalSeconds : FirebaseSettingData.DefaultMinimumFetchIntervalSeconds));
                    }

                    EditorGUILayout.HelpBox(
                        "Ключ Remote Config совпадает с ID теста, значение — с именем группы. " +
                        "Без Remote Config используются контрольные группы. Для экспериментов Firebase включите Analytics.", MessageType.Info);
                    FirebaseABTestsSettingsGUI.Draw(_currentSettings.Firebase);

                    GUILayout.Space(10);
                    EditorGUILayout.LabelField("Установка пакетов", EditorStyles.miniBoldLabel);
                    EditorGUILayout.LabelField("Версия Unity SDK", FirebasePackageInstaller.UnityVersion + " (закреплена)");
                    EditorGUILayout.HelpBox(_firebaseInstalledStatus, MessageType.None);
                    EditorGUILayout.HelpBox(
                        "Analytics 23.2.0; Remote Config 23.1.0; Crashlytics / NDK 20.1.1; Common 22.2.1.\n" +
                        "Устанавливаются Analytics, Remote Config и Crashlytics. Firebase Unity требует Android minSdk 23.", MessageType.Info);
                    if ((int)PlayerSettings.Android.minSdkVersion < FirebasePackageInstaller.MinimumAndroidSdk)
                        EditorGUILayout.HelpBox("В Player Settings требуется Android Minimum API Level 23 или выше.", MessageType.Warning);
                    using (new EditorGUI.DisabledScope(!_snapshotReady || FirebasePackageInstaller.IsBusy || AppLovinPackageInstaller.IsBusy || EditorApplication.isCompiling ||
                               EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode))
                    {
                        using (new EditorGUI.DisabledScope(_hasFirebase))
                            if (GUILayout.Button("Install Firebase " + FirebasePackageInstaller.UnityVersion))
                                FirebasePackageInstaller.InstallFirebaseMenu();
                        using (new EditorGUI.DisabledScope(!_hasFirebase || _firebaseRequiredVersionInstalled))
                            if (GUILayout.Button("Заменить Firebase на " + FirebasePackageInstaller.UnityVersion))
                                FirebasePackageInstaller.ReplaceFirebaseMenu();
                    }
                    if (!string.IsNullOrEmpty(FirebasePackageInstaller.Status))
                        EditorGUILayout.HelpBox(FirebasePackageInstaller.Status, MessageType.None);
                });
        }
        
        private void DrawAdjustSettings()
        {
            _currentSettings.Adjust.Enabled = DrawModuleSection(
                "Adjust",
                "Отправка событий с параметрами в Adjust и выбор окружения.",
                _currentSettings.Adjust.Enabled,
                () =>
                {
                    var adjust = _currentSettings.Adjust;
                    adjust.Key = EditorGUILayout
                        .TextField(new GUIContent("Key", "App token приложения в Adjust: 12 символов, строчная латиница и цифры."),
                            adjust.Key);
                    if (!FirstOpenClaim.IsValidAdjustAppToken(adjust.Key))
                    {
                        EditorGUILayout.HelpBox(
                            "Key — app token Adjust: ровно 12 символов a–z и 0–9, без пробелов " +
                            "(Adjust → приложение → App token). С другим значением билд не соберётся.",
                            MessageType.Error);
                    }

                    adjust.Environment = (AdjustSettingData.AdjustEnvironment)EditorGUILayout
                        .EnumPopup("Environment", adjust.Environment);
                    if (adjust.Environment == AdjustSettingData.AdjustEnvironment.Sandbox)
                    {
                        adjust.AllowSandboxInRelease = EditorGUILayout.Toggle(
                            new GUIContent("Allow Sandbox in release",
                                "Разрешить Sandbox в сборке без Development Build. Только для тестов: такие установки " +
                                "не попадут в продовую статистику Adjust."),
                            adjust.AllowSandboxInRelease);
                        EditorGUILayout.HelpBox(
                            adjust.AllowSandboxInRelease
                                ? "Sandbox разрешён и в релизных сборках. Не загружайте такую сборку в стор: её установки " +
                                  "не попадут в продовую статистику Adjust."
                                : "Sandbox — только для Development Build: релизная сборка с Sandbox остановится. " +
                                  "Для стора выберите Production.",
                            MessageType.Warning);
                    }
                });
        }

        private void DrawInAppPurchaseSettings()
        {
            _currentSettings.InAppPurchase.Enabled = DrawModuleSection(
                "In-App Purchase",
                "Amazon IAP: подписки, расходуемые и разовые покупки. Права определяет чек Amazon; " +
                "награды начисляет игра по событиям SDK (см. README модуля).",
                _currentSettings.InAppPurchase.Enabled,
                () =>
                {
                    using (new EditorGUI.DisabledScope(IsEditorBusy))
                        if (GUILayout.Button("Import from Unity IAP")) ImportUnityIapCatalog();
                    EditorGUILayout.HelpBox(
                        "Импорт добавляет новые товары из Unity IAP Catalog. Используется SKU AmazonApps, " +
                        "если он задан, иначе общий Product ID. Существующие товары сохраняются. " +
                        "После проверки нажмите Save Settings.", MessageType.Info);
                    GUILayout.Space(10);

                    _currentSettings.InAppPurchase.SubscriptionBannerCloseButtonDelay = Mathf.Max(0f, EditorGUILayout
                        .FloatField(new GUIContent("Sub Banner Close Delay (s)",
                            "Через сколько секунд после показа баннера подписки (ShowSubBanner) появляется крестик. " +
                            "0 — сразу. Одно значение для всех подписок и плейсментов."),
                            _currentSettings.InAppPurchase.SubscriptionBannerCloseButtonDelay));
                    GUILayout.Space(6);

                    GUILayout.Label("Subscription Products:", EditorStyles.miniBoldLabel);

                    for (int i = 0; i < _currentSettings.InAppPurchase.SubscriptionProducts.Count; i++)
                    {
                        var product = _currentSettings.InAppPurchase.SubscriptionProducts[i];
                        EditorGUILayout.BeginVertical(EditorStyles.helpBox);

                        product.Enabled = EditorGUILayout.Toggle("Enabled", product.Enabled);

                        if (product.Enabled)
                        {
                            product.ProductId = EditorGUILayout.TextField("Product ID", product.ProductId);
                            product.DisplayName = EditorGUILayout.TextField("Display Name", product.DisplayName);

                            // Без Math.Max: 0 — это осознанный признак «не задано», по нему
                            // не сохранится конфиг и не соберётся билд (IAP-15).
                            product.TermDays = EditorGUILayout.IntField("Term (days)", product.TermDays);

                            if (product.TermDays <= 0)
                            {
                                EditorGUILayout.HelpBox(
                                    "Term (days) не задан. Укажи реальный период подписки из консоли Amazon " +
                                    "(например, 7 для недельной) — от него считаются оплаченные периоды. " +
                                    "Без него настройки не сохранятся, а билд не соберётся.",
                                    MessageType.Error);
                            }

                            product.TestTermMinutes = EditorGUILayout.IntField("Term minutes (TEST)", product.TestTermMinutes);

                            if (product.TestTermMinutes > 0)
                            {
                                EditorGUILayout.HelpBox(
                                    $"ТЕСТОВЫЙ режим: период подписки — {product.TestTermMinutes} мин вместо " +
                                    $"{product.TermDays} дн. Продления считаются локально, поэтому короткий срок " +
                                    "позволяет проверить их реальным временем за минуты. Перед продакшн-релизом " +
                                    "верни 0 — иначе игроки будут получать периоды каждые несколько минут.",
                                    MessageType.Warning);
                            }

                            // Мини-игра хаба по подписке: игра открыта, пока подписка оплачена.
                            product.MiniGameId = EditorGUILayout.TextField(
                                new GUIContent("Mini-Game ID", "Id мини-игры хаба: строчные латинские буквы, цифры и '_', до 40 символов, уникальный. Непустой — подписка продаёт доступ к мини-игре. Пусто — обычная подписка."),
                                product.MiniGameId);

                            if (!string.IsNullOrWhiteSpace(product.MiniGameId))
                                product.PriceUsd = Mathf.Max(0f, EditorGUILayout.FloatField(
                                    new GUIContent("Price USD", "Базовая цена периода в консоли Amazon; 0 = не задано. Цену не назначает: хаб показывает её, пока стор не прислал свою, и она уходит в события покупки."),
                                    product.PriceUsd));

                            product.TermSku = EditorGUILayout.TextField(
                                new GUIContent("Term SKU", "Term SKU подписки из консоли Amazon. По нему Amazon отдаёт строку цены (хаб, события покупки). Пусто — цена берётся по Product ID."),
                                product.TermSku);

                            DrawSubscriptionBanner(product, i);
                        }

                        if (GUILayout.Button("Remove Subscription", GUILayout.Height(20)))
                        {
                            _currentSettings.InAppPurchase.SubscriptionProducts.RemoveAt(i);
                            i--;
                            EditorGUILayout.EndVertical();
                            GUILayout.Space(5);
                            continue;
                        }

                        EditorGUILayout.EndVertical();
                        GUILayout.Space(5);
                    }

                    if (GUILayout.Button("Add Subscription Product"))
                    {
                        // Свежая подписка с TermDays = 0 сразу «не задана» — это задумано.
                        _currentSettings.InAppPurchase.SubscriptionProducts.Add(new SubscriptionProduct());
                    }

                    GUILayout.Space(10);
                    GUILayout.Label("Consumable Products:", EditorStyles.miniBoldLabel);

                    for (int i = 0; i < _currentSettings.InAppPurchase.ConsumableProducts.Count; i++)
                    {
                        var product = _currentSettings.InAppPurchase.ConsumableProducts[i];
                        EditorGUILayout.BeginVertical(EditorStyles.helpBox);

                        product.Enabled = EditorGUILayout.Toggle("Enabled", product.Enabled);

                        if (product.Enabled)
                        {
                            product.ProductId = EditorGUILayout.TextField("Product ID", product.ProductId);
                            product.DisplayName = EditorGUILayout.TextField("Display Name", product.DisplayName);
                        }

                        if (GUILayout.Button("Remove Consumable", GUILayout.Height(20)))
                        {
                            _currentSettings.InAppPurchase.ConsumableProducts.RemoveAt(i);
                            i--;
                            EditorGUILayout.EndVertical();
                            GUILayout.Space(5);
                            continue;
                        }

                        EditorGUILayout.EndVertical();
                        GUILayout.Space(5);
                    }

                    if (GUILayout.Button("Add Consumable Product"))
                    {
                        _currentSettings.InAppPurchase.ConsumableProducts.Add(new ConsumableProduct());
                    }

                    GUILayout.Space(10);
                    GUILayout.Label("Non-Consumable Products (разовые покупки):", EditorStyles.miniBoldLabel);

                    for (int i = 0; i < _currentSettings.InAppPurchase.NonConsumableProducts.Count; i++)
                    {
                        var product = _currentSettings.InAppPurchase.NonConsumableProducts[i];
                        EditorGUILayout.BeginVertical(EditorStyles.helpBox);

                        product.Enabled = EditorGUILayout.Toggle("Enabled", product.Enabled);

                        if (product.Enabled)
                        {
                            product.ProductId = EditorGUILayout.TextField("Product ID", product.ProductId);
                            product.DisplayName = EditorGUILayout.TextField("Display Name", product.DisplayName);

                            // Мини-игра хаба: непустой MiniGameId. Пусто — обычный товар игры.
                            product.MiniGameId = EditorGUILayout.TextField(
                                new GUIContent("Mini-Game ID", "Id мини-игры хаба: строчные латинские буквы, цифры и '_', до 40 символов, уникальный. Пусто — обычный товар."),
                                product.MiniGameId);

                            if (!string.IsNullOrWhiteSpace(product.MiniGameId))
                                product.PriceUsd = Mathf.Max(0f, EditorGUILayout.FloatField(
                                    new GUIContent("Price USD", "Базовая цена товара в консоли Amazon; 0 = не задано. Цену не назначает: хаб показывает её, пока стор не прислал свою, и она уходит в события покупки."),
                                    product.PriceUsd));
                        }

                        if (GUILayout.Button("Remove Non-Consumable", GUILayout.Height(20)))
                        {
                            _currentSettings.InAppPurchase.NonConsumableProducts.RemoveAt(i);
                            i--;
                            EditorGUILayout.EndVertical();
                            GUILayout.Space(5);
                            continue;
                        }

                        EditorGUILayout.EndVertical();
                        GUILayout.Space(5);
                    }

                    if (GUILayout.Button("Add Non-Consumable Product"))
                    {
                        _currentSettings.InAppPurchase.NonConsumableProducts.Add(new NonConsumableProduct());
                    }
                });
        }

        // Раскрытые блоки «Subscription Banner» по индексу подписки — только состояние UI.
        private readonly HashSet<int> _expandedSubscriptionBanners = new();

        private void DrawSubscriptionBanner(SubscriptionProduct product, int index)
        {
            product.BannerPlacements ??= new List<SubscriptionBannerPlacement>();
            SubscriptionBannerSettingsStore.EnsureDefaultPlacement(product.BannerPlacements);
            var placements = product.BannerPlacements;

            GUILayout.Space(4);
            bool expanded = EditorGUILayout.Foldout(_expandedSubscriptionBanners.Contains(index),
                $"Subscription Banner ({placements.Count} placement{(placements.Count == 1 ? "" : "s")})", true);
            if (expanded)
                _expandedSubscriptionBanners.Add(index);
            else
            {
                _expandedSubscriptionBanners.Remove(index);
                return;
            }

            SubscriptionBannerSettingsStore.GetProjectOrientations(out bool horizontal, out bool vertical);
            string orientation = horizontal && vertical ? "горизонтальная и вертикальная"
                : horizontal ? "горизонтальная" : "вертикальная";

            EditorGUILayout.HelpBox(
                $"Показ: AmznGoDSDKCore.Instance.ShowSubBanner(\"{product.ProductId}\", placement). " +
                "Без плейсмента картинки идут по кругу. Ориентация проекта в Player Settings — " +
                $"{orientation}: картинки задаются для неё, а префаб выбирается по экрану устройства.",
                MessageType.None);

            for (int p = 0; p < placements.Count; p++)
            {
                var placement = placements[p];
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);

                if (p == 0)
                {
                    EditorGUILayout.LabelField("Placement", $"{SubscriptionBannerSettings.DefaultPlacementName} (по умолчанию)");
                }
                else
                {
                    EditorGUILayout.BeginHorizontal();
                    placement.Name = EditorGUILayout.TextField("Placement", placement.Name);
                    if (GUILayout.Button("Remove", GUILayout.Width(70)))
                    {
                        placements.RemoveAt(p);
                        p--;
                        EditorGUILayout.EndHorizontal();
                        EditorGUILayout.EndVertical();
                        continue;
                    }
                    EditorGUILayout.EndHorizontal();
                }

                if (horizontal)
                    placement.Horizontal = (Sprite)EditorGUILayout.ObjectField(
                        "Horizontal Sprite", placement.Horizontal, typeof(Sprite), false);

                if (vertical)
                    placement.Vertical = (Sprite)EditorGUILayout.ObjectField(
                        "Vertical Sprite", placement.Vertical, typeof(Sprite), false);

                bool hasAny = placement.Horizontal != null || placement.Vertical != null;
                bool missingOrientation = (horizontal && placement.Horizontal == null)
                                          || (vertical && placement.Vertical == null);
                if (!hasAny)
                {
                    EditorGUILayout.HelpBox(p == 0
                            ? "Картинка не задана: плейсмент по умолчанию — запасной для остальных, без картинки он не покажется."
                            : "Картинка не задана: вместо неё покажется картинка плейсмента по умолчанию.",
                        p == 0 ? MessageType.Warning : MessageType.Info);
                }
                else if (missingOrientation)
                {
                    EditorGUILayout.HelpBox(
                        "Картинка задана не для всех ориентаций: на таком экране растянется картинка другой ориентации.",
                        MessageType.Warning);
                }

                EditorGUILayout.EndVertical();
            }

            if (GUILayout.Button("Add Placement"))
                placements.Add(new SubscriptionBannerPlacement());

            string problem = SubscriptionBannerSettingsStore.DescribePlacementProblem(placements);
            if (problem != null)
                EditorGUILayout.HelpBox($"Плейсменты: {problem}. Настройки не сохранятся.", MessageType.Error);
        }

        private void ImportUnityIapCatalog()
        {
            string path = InAppPurchaseCatalogHelper.FindCatalogPath();
            if (string.IsNullOrEmpty(path))
                path = EditorUtility.OpenFilePanel("Выберите Unity IAP Catalog (IAPProductCatalog.json)",
                    Application.dataPath, "json");
            if (string.IsNullOrEmpty(path)) return;

            try
            {
                var result = InAppPurchaseCatalogHelper.ImportFile(_currentSettings.InAppPurchase, path,
                    () => Undo.RegisterCompleteObjectUndo(this, "Import Unity IAP Catalog"));
                Repaint();
                EditorUtility.DisplayDialog("Import from Unity IAP", result.GetSummary(), "OK");
            }
            catch (Exception ex)
            {
                EditorUtility.DisplayDialog("Ошибка импорта Unity IAP",
                    "Не удалось прочитать каталог Unity IAP. Настройки не изменены.\n\n" + ex.Message, "OK");
            }
        }

        private void DrawDebugConsoleSettings()
        {
            _currentSettings.DebugConsole.Enabled = DrawModuleSection(
                "In-Game Debug Console",
                "Встроенная консоль для отладки: просмотр логов, ошибок и выполнение команд прямо в игре.",
                _currentSettings.DebugConsole.Enabled,
                null);
        }

        private void DrawAnalyticsSettings()
        {
            _currentSettings.Analytics.Enabled = DrawModuleSection(
                "Analytics",
                "Кастомный HTTP-трекер /v1/events: paid/free_first_open, cp_impression, cp_click. Единый владелец device_id_hash и очереди ретраев.",
                _currentSettings.Analytics.Enabled,
                () =>
                {
                    // Backend и ключ зашиты в SDK — правятся только в AnalyticsSettingData.
                    EditorGUI.BeginDisabledGroup(true);
                    EditorGUILayout.TextField("Backend URL (fixed)", _currentSettings.Analytics.BaseUrl);
                    EditorGUILayout.TextField("API Key (fixed)", _currentSettings.Analytics.ApiKey);
                    EditorGUILayout.TextField("App ID (auto)", UnityEditor.PlayerSettings.applicationIdentifier);
                    EditorGUI.EndDisabledGroup();
                    _currentSettings.Analytics.AppType = (AnalyticsAppType)EditorGUILayout
                        .EnumPopup("App Type", _currentSettings.Analytics.AppType);

                    // Тип сбрасывается при каждом запуске редактора — подсказываем, почему
                    // поле снова пустое и чем это грозит, пока его не выставили.
                    if (_currentSettings.Analytics.AppType == AnalyticsAppType.None)
                    {
                        EditorGUILayout.HelpBox(
                            "App Type не выбран. Значение сбрасывается при каждом запуске Unity Editor — " +
                            "выбери Free или Paid и нажми Save Settings, иначе билд не соберётся.",
                            MessageType.Error);
                    }

                    DrawConsoleIdField();
                });
        }

        /// <summary>
        /// Console ID из админки BI. Проверки — те же, что у <see cref="ConsoleIdBuildGuard"/>,
        /// но сразу при вводе, короткими подсказками.
        /// </summary>
        private void DrawConsoleIdField()
        {
            var analytics = _currentSettings.Analytics;
            string previous = analytics.ConsoleId ?? string.Empty;
            // Бандл Android, даже если активна другая платформа: с ним сверяет и сборка APK.
            string bundle = ConsoleIdBuildGuard.ProjectBundle;

            // Пробелы срезаем сразу: ID вставляют из админки копированием, и лишний пробел
            // не должен выглядеть как ошибка формата.
            string consoleId = EditorGUILayout.TextField(
                new GUIContent("Console ID",
                    "ID игры из админки BI → «Игры» (выдаётся вместе с игрой или в её карточке), например " +
                    ConsoleId.Example + ". Тот же ID стоит в начале App title в консоли Amazon. Пусто, пока игре " +
                    "не выдали ID."),
                previous).Trim();

            if (consoleId != previous)
            {
                // Штамп бандла: ID принадлежит одной игре, и копия шаблона с другим бандлом
                // не соберётся, пока ей не выдадут свой ID.
                analytics.ConsoleIdBundle = ConsoleIdBuildGuard.StampAfterEdit(
                    previous, consoleId, analytics.ConsoleIdBundle, bundle);
                analytics.ConsoleId = consoleId;
            }

            if (consoleId.Length == 0)
            {
                EditorGUILayout.HelpBox(
                    "Console ID не задан. Его выдаёт админка BI на странице «Игры»: новой игре — вместе с ней " +
                    "(«+ Добавить игру»), существующей — в её карточке («Выдать Console ID»). Впишите его до первой " +
                    "сборки: по нему BI сам свяжет бандл, токен Adjust и ASIN. Без ID игра работает как раньше.",
                    MessageType.Info);
                return;
            }

            if (!ConsoleId.IsValid(consoleId))
            {
                EditorGUILayout.HelpBox(
                    "Формат: F (free) или P (paid), 6 цифр, дефис и номер копии — например " + ConsoleId.Example + ". " +
                    "С таким ID билд не соберётся.",
                    MessageType.Error);
                return;
            }

            if (string.IsNullOrEmpty(analytics.ConsoleIdBundle))
            {
                EditorGUILayout.HelpBox(
                    "ID не привязан к бандлу (конфиг правили вручную?). Сотрите ID и введите его заново, " +
                    "иначе билд не соберётся.",
                    MessageType.Error);
            }
            else if (analytics.ConsoleIdBundle != bundle)
            {
                EditorGUILayout.HelpBox(
                    "Console ID вводили для " + analytics.ConsoleIdBundle + ", а текущий бандл Android — " + bundle + ". " +
                    "Это копия шаблона? Новой игре (в том числе из шаблона) выдайте ID в админке BI: «Игры» → " +
                    "«+ Добавить игру»; «Копия игры» — только для перезалива, платной версии или той же игры в " +
                    "другом аккаунте. Если бандл этой же игры сменили намеренно — сотрите ID и введите его " +
                    "заново. Иначе билд не соберётся.",
                    MessageType.Error);
            }
            else
            {
                EditorGUILayout.HelpBox("ID введён для " + analytics.ConsoleIdBundle, MessageType.None);
            }

            // Зеркальный enum редактора совпадает с рантаймовым по числам (см. AnalyticsSettingData).
            char expected = ConsoleId.LetterFor((Runtime.AnalyticsAppType)(int)analytics.AppType);
            if (expected != '\0' && consoleId[0] != expected)
            {
                EditorGUILayout.HelpBox(
                    "Буква " + consoleId[0] + " — " + (consoleId[0] == 'F' ? "free" : "paid") + "-листинг, а App Type = " +
                    analytics.AppType + ". Выставьте верный App Type или впишите ID этой версии, иначе билд не соберётся.",
                    MessageType.Error);
            }
        }

        private bool DrawModuleSection(string title, string description, bool enabled, Action content)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();
            var newEnabled = EditorGUILayout.Toggle(enabled, GUILayout.Width(18));
            EditorGUILayout.BeginVertical();
            EditorGUILayout.LabelField(title, EditorStyles.boldLabel);
            EditorGUILayout.LabelField(description, ModuleDescriptionStyle);
            EditorGUILayout.EndVertical();
            EditorGUILayout.EndHorizontal();

            if (newEnabled && content != null)
            {
                GUILayout.Space(6);
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                content();
                EditorGUILayout.EndVertical();
            }

            EditorGUILayout.EndVertical();
            GUILayout.Space(10);

            return newEnabled;
        }

        private GUIStyle ModuleDescriptionStyle =>
            _moduleDescriptionStyle ??= new GUIStyle(EditorStyles.miniLabel) { wordWrap = true };
    }
}
