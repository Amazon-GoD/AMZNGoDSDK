using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace AMZNGoDSDK.Runtime
{
    public sealed class AmznGoDSDKCore : MonoBehaviourSingletonPersistent<AmznGoDSDKCore>
    {
        // Версия пакета: единый источник — SdkPackageVersion (его же проставляет релизный пайплайн).
        public const string SdkVersion = SdkPackageVersion.Value;


#if AMZN_ADJUST_ENABLED
        private AdjustModule _adjustModule;
#endif
#if AMZN_APPMETRICA_ENABLED
        private AppMetricaModule _appMetricaModule;
#endif
#if AMZN_CROSSPROMO_ENABLED
        private CrossPromoModule _crossPromoModule;
#endif
#if AMZN_IAP_ENABLED
        private InAppPurchaseModule _inAppPurchaseModule;
#endif
#if AMZN_FIREBASE_ENABLED
        private FirebaseModule _firebaseModule;
#endif
#if AMZN_INTERNETCONNECTION_ENABLED
        private InternetConnectionModule _internetConnectionModule;
#endif
#if AMZN_ANALYTICS_ENABLED
        private AnalyticsModule _analyticsModule;
#endif
#if AMZN_APPLOVIN_ENABLED
        private AppLovinModule _appLovinModule;
#endif

        [Header("Debug")]
        [SerializeField, Tooltip("Симулирует исчерпание капов CP после загрузки конфига. " +
            "Переключает рекламу на AppLovin, не изменяя реальные счётчики. По умолчанию выключено.")]
        private bool _debugForceCrossPromoCapsExhausted;

        /// <summary>Обратимая симуляция исчерпания капов CP для проверки медиации MAX.</summary>
        public bool DebugForceCrossPromoCapsExhausted
        {
            get => _debugForceCrossPromoCapsExhausted;
            set
            {
                _debugForceCrossPromoCapsExhausted = value;
#if AMZN_CROSSPROMO_ENABLED
                if (_crossPromoModule != null)
                    _crossPromoModule.DebugForceCapsExhausted = value;
#endif
            }
        }

        public bool Enabled { get; private set; }
        public bool IsInitialized { get; private set; }

        public event Action OnInitializationComplete;

#if UNITY_EDITOR && AMZN_CROSSPROMO_ENABLED
        private void OnValidate()
        {
            if (Application.isPlaying)
                DebugForceCrossPromoCapsExhausted = _debugForceCrossPromoCapsExhausted;
        }
#endif

        #region Awake
        protected override void OnAwake()
        {
            SdkSettingsData sdkSettingsData = DataLoader.LoadSettings();

            Enabled = sdkSettingsData.Enabled;
            
            if (!Enabled)
            {
                gameObject.SetActive(Enabled);
                return;
            }

            var analyticsSettings = sdkSettingsData.Analytics;
            var internetSettings = sdkSettingsData.InternetConnection;
            var firebaseSettings = sdkSettingsData.Firebase;
            var crossPromoSettings = sdkSettingsData.CrossPromo;
            var appMetricaSettings = sdkSettingsData.AppMetrica;
            var adjustSettings = sdkSettingsData.Adjust;
            var inAppPurchaseSettings = sdkSettingsData.InAppPurchase;
            var appLovinSettings = sdkSettingsData.AppLovin;

            // Доверенное время для периодов подписки (IAP-14) ходит за заголовком Date на
            // бэкенд аналитики — подставляем настроенный адрес, а не только дефолтный.
            if (!string.IsNullOrWhiteSpace(analyticsSettings.BaseUrl))
                SdkTrustedTime.BaseUrl = analyticsSettings.BaseUrl;

#if AMZN_INTERNETCONNECTION_ENABLED
            EnsureInternetConnectionModule();
#endif
#if AMZN_FIREBASE_ENABLED
            EnsureFirebaseModule();
#endif
#if AMZN_ANALYTICS_ENABLED
            EnsureAnalyticsModule();
#endif
#if AMZN_APPLOVIN_ENABLED
            EnsureAppLovinModule();
#endif
#if AMZN_ADJUST_ENABLED
            EnsureAdjustModule();
#endif
#if AMZN_APPMETRICA_ENABLED
            EnsureAppMetricaModule();
#endif
#if AMZN_CROSSPROMO_ENABLED
            EnsureCrossPromoModule();
            // Banner UI is an optional sample placed in a scene by the integrator.
#endif
#if AMZN_IAP_ENABLED
            EnsureInAppPurchaseModule();
#endif
#if AMZN_DEBUGCONSOLE_ENABLED
            EnsureOptionalPrefab("AMZNGoDSDK/IngameDebugConsole", "IngameDebugConsole");
#endif

            #region Constructs

#if AMZN_INTERNETCONNECTION_ENABLED
            _internetConnectionModule.Construct(internetSettings.Enabled, internetSettings);
#endif

#if AMZN_ANALYTICS_ENABLED
            // Токен Adjust уходит в first_open, только если модуль Adjust включён в настройках.
            // Профиль игры (с 1.0.11) здесь не читается: Analytics вызовет провайдер, только когда
            // first_open действительно уходит.
            _analyticsModule.Construct(
                analyticsSettings.Enabled,
                analyticsSettings.BaseUrl,
                analyticsSettings.ApiKey,
                analyticsSettings.AppType,
                crossPromoSettings.DefaultPromotedAppId,
                analyticsSettings.ConsoleId,
                adjustSettings != null && adjustSettings.Enabled ? adjustSettings.Key : null,
                CreateGameProfileProvider(firebaseSettings, appMetricaSettings, appLovinSettings));
#endif

#if AMZN_FIREBASE_ENABLED
            _firebaseModule.Construct(firebaseSettings);
            // Без Remote Config выключателя нет: реклама и подписки включены.
            if (_firebaseModule.IsRemoteConfigConfigured)
            {
                SdkMonetization.Begin(_firebaseModule.LastMonetizationDecision);
                _firebaseModule.OnMonetizationResolved += SdkMonetization.Resolve;
            }
#endif

#if AMZN_CROSSPROMO_ENABLED
            _crossPromoModule.Construct(crossPromoSettings);
            _crossPromoModule.DebugForceCapsExhausted = _debugForceCrossPromoCapsExhausted;
            // SDK Settings default; the game can override it at runtime.
            _crossPromoModule.SetAppLovinBannerFallbackEnabled(
                appLovinSettings == null || !appLovinSettings.BannerFallbackDisabled);
            // The creative is switched off only together with an enabled AppLovin module:
            // a flag left in the config of a disabled module must not empty the banner slot.
            _crossPromoModule.SetBannerProviderEnabled(BannerProvider.CrossPromo,
                appLovinSettings == null || !appLovinSettings.Enabled || !appLovinSettings.CrossPromoBannerDisabled);
#endif
            
#if AMZN_APPMETRICA_ENABLED
            _appMetricaModule.Construct(
                appMetricaSettings.Enabled,
                appMetricaSettings.Key);
#endif
            
#if AMZN_ADJUST_ENABLED
            var adjustEnvironment = adjustSettings.Environment == AdjustSettingData.AdjustEnvironment.Production
                ? AdjustSdk.AdjustEnvironment.Production
                : AdjustSdk.AdjustEnvironment.Sandbox;
            
            _adjustModule.Construct(
                adjustSettings.Enabled,
                adjustSettings.Key,
                adjustEnvironment);
#if AMZN_FIREBASE_ENABLED
            if (_adjustModule.Enabled && _firebaseModule.IsRemoteConfigConfigured)
                _adjustModule.DeferInitialization();
#endif
#endif

#if AMZN_IAP_ENABLED
            _inAppPurchaseModule.Construct(inAppPurchaseSettings);
#if AMZN_CROSSPROMO_ENABLED
            // Нативный баннер MAX рисуется поверх любого Unity UI, в том числе поверх баннера подписки.
            _inAppPurchaseModule.SubscriptionBannerVisibilityChanged += _crossPromoModule.SetCoveredBySubscriptionBanner;
#endif
#endif

#if AMZN_APPLOVIN_ENABLED
            _appLovinModule.Construct(
                appLovinSettings.Enabled,
                appLovinSettings.SdkKey,
                appLovinSettings.InterstitialAdUnitId,
                appLovinSettings.RewardedAdUnitId,
                appLovinSettings.VerboseLogging,
                appLovinSettings.InterstitialAdPlacement,
                appLovinSettings.RewardedAdPlacement,
                appLovinSettings.BannerAdUnitId,
                appLovinSettings.BannerPosition);
#endif

            #endregion
            
            var modules = new List<ModuleBase>();
#if AMZN_ANALYTICS_ENABLED
            modules.Add(_analyticsModule);
#endif
#if AMZN_FIREBASE_ENABLED
            modules.Add(_firebaseModule);
#endif
#if AMZN_CROSSPROMO_ENABLED
            modules.Add(_crossPromoModule);
#endif
#if AMZN_APPMETRICA_ENABLED
            modules.Add(_appMetricaModule);
#endif
#if AMZN_ADJUST_ENABLED
            modules.Add(_adjustModule);
#endif
#if AMZN_IAP_ENABLED
            modules.Add(_inAppPurchaseModule);
#endif
#if AMZN_APPLOVIN_ENABLED
            modules.Add(_appLovinModule);
#endif

            // Реестр — единственный канал межмодульных вызовов после разрезания на
            // per-module сборки (модули не видят сборку фасада, см. SdkModuleRegistry).
#if AMZN_INTERNETCONNECTION_ENABLED
            SdkModuleRegistry.Register(_internetConnectionModule);
#endif
            foreach (var module in modules)
                SdkModuleRegistry.Register(module);

            StartCoroutine(InitializeWhenReady(modules.ToArray()));
        }
        #endregion

        #region Monetization switch

        /// <summary>
        /// Whether ads and subscriptions are allowed. Controlled by one Firebase Remote Config
        /// parameter (SDK Settings → Firebase → Monetization Remote Config Key, by default
        /// <c>monetization_enable</c>). While false, ads do not show (<c>onClose</c> still fires, and
        /// <c>ShowRewarded</c> grants the reward right away), both banners are hidden,
        /// <c>ShowSubBanner</c> returns false and <c>BuyProduct</c> rejects subscriptions. Active
        /// subscriptions keep working. Hide your own subscription buttons by this flag.
        /// <para>
        /// Also false during the very first launch until Firebase answers (bounded by the fetch
        /// timeout). Always true when Firebase or Remote Config is off in SDK Settings.
        /// </para>
        /// </summary>
        public bool IsMonetizationEnabled => SdkMonetization.IsEnabled;

        /// <summary>
        /// Raised when <see cref="IsMonetizationEnabled"/> changes, at most a few seconds after the
        /// start. Read the property as well: the value may be final before you subscribe.
        /// </summary>
        public event Action<bool> OnMonetizationChanged
        {
            add => SdkMonetization.Changed += value;
            remove => SdkMonetization.Changed -= value;
        }

        /// <summary>
        /// Реклама выключена — запрос закрывается сразу, до источников и аналитики. Награда за
        /// rewarded выдаётся без показа: ролика нет не по вине игрока, и кнопка должна сработать.
        /// </summary>
        private static bool CloseAdWhileMonetizationOff(Action onClose, Action onRewarded = null)
        {
            if (SdkMonetization.IsEnabled)
                return false;

            Debug.Log("[AMZNGoDSDK] Ad request closed without an ad: ads are switched off by Remote Config or its first response is pending." +
                      (onRewarded != null ? " Reward granted." : string.Empty));

            // Исключение в выдаче награды не должно оставить игру без onClose.
            try { onRewarded?.Invoke(); }
            catch (Exception exception) { Debug.LogException(exception); }

            onClose?.Invoke();
            return true;
        }

        #endregion

        #region Ads (cross-promo -> AppLovin mediation)

        // Порядок источников фиксирован: пока у кросс-промо остаются креативы с незакрытым
        // cap'ом, показывает оно. Как только капы выбраны всеми креативами, HasFill гаснет
        // и показы уходят в медиацию AppLovin. Если MAX не готов, возвращаемся к JSON
        // сверх cap, сохраняя остальные правила выбора и накопленные счётчики.
        // При отключённом модуле AppLovin cap кросс-промо не применяется.
        //
        // Решение принимается ДО передачи запроса в модуль. Войдя в CrossPromoModule.Show*,
        // отыграть назад уже нельзя: не найдя что показать, модуль сам закрывает запрос через
        // onClose, и подставить медиацию было бы поздно — показ бы просто пропал.

        /// <summary>
        /// Shows an ad: cross-promo while it still has creatives left, AppLovin mediation
        /// once every creative has burned its cap, then JSON beyond the caps if MAX is not ready.
        /// <paramref name="onClose"/> always fires
        /// exactly once — including when neither source can serve.
        /// </summary>
        public void ShowVideoPromo(Action onClose = null, Action onCTAClick = null)
        {
            if (CloseAdWhileMonetizationOff(onClose)) return;
            if (TryShowCrossPromoVideo(onClose, onCTAClick)) return;
            if (TryShowMediationInterstitial(onClose)) return;
            if (TryShowCrossPromoFallback(false, onClose, onCTAClick)) return;
            onClose?.Invoke();
        }

        /// <summary>Shows an interstitial: cross-promo within caps, MAX, then JSON beyond caps.</summary>
        public void ShowInterstitial(Action onClose = null, Action onCTAClick = null)
        {
            if (CloseAdWhileMonetizationOff(onClose)) return;
            if (TryShowCrossPromoInterstitial(onClose, onCTAClick)) return;
            if (TryShowMediationInterstitial(onClose)) return;
            if (TryShowCrossPromoFallback(false, onClose, onCTAClick)) return;
            onClose?.Invoke();
        }

        /// <summary>
        /// Shows a rewarded ad: cross-promo within caps, MAX, then JSON beyond caps.
        /// <paramref name="onRewarded"/> fires when the video completes (cross-promo) or when
        /// MAX grants the reward (mediation), always before <paramref name="onClose"/>.
        /// While <see cref="IsMonetizationEnabled"/> is false no ad is shown and both callbacks
        /// fire immediately: the player gets the reward for free.
        /// </summary>
        public void ShowRewarded(Action onClose = null, Action onCTAClick = null, Action onRewarded = null)
        {
            if (CloseAdWhileMonetizationOff(onClose, onRewarded)) return;
            if (TryShowCrossPromoRewarded(onClose, onCTAClick, onRewarded)) return;
            if (TryShowMediationRewarded(onClose, onRewarded)) return;
            if (TryShowCrossPromoFallback(true, onClose, onCTAClick, onRewarded)) return;
            onClose?.Invoke();
        }

#if AMZN_CROSSPROMO_ENABLED
        /// <summary>
        /// Может ли кросс-промо закрыть запрос прямо сейчас. Побочный эффект намеренный:
        /// при отсутствии фила подталкивает фоновую дозагрузку конфига — уйдя в медиацию,
        /// кросс-промо больше не попадёт в свой no_fill-путь и сам себя не разбудит.
        /// </summary>
        private bool CanServeCrossPromo()
        {
            if (_crossPromoModule == null || !_crossPromoModule.Enabled)
                return false;

            if (_crossPromoModule.HasFill)
                return true;

            _crossPromoModule.EnsureConfigRefresh("показ ушёл в медиацию");
            return false;
        }

        private bool TryShowCrossPromoVideo(Action onClose, Action onCTAClick)
        {
            if (!CanServeCrossPromo()) return false;

            _crossPromoModule.ShowVideoPromo(onClose, onCTAClick);
            return true;
        }

        private bool TryShowCrossPromoInterstitial(Action onClose, Action onCTAClick)
        {
            if (!CanServeCrossPromo()) return false;

            _crossPromoModule.ShowInterstitial(onClose, onCTAClick);
            return true;
        }

        private bool TryShowCrossPromoRewarded(Action onClose, Action onCTAClick, Action onRewarded)
        {
            if (!CanServeCrossPromo()) return false;

            _crossPromoModule.ShowRewarded(onClose, onCTAClick, onRewarded);
            return true;
        }

        private bool TryShowCrossPromoFallback(bool rewarded, Action onClose, Action onCTAClick, Action onRewarded = null)
        {
#if AMZN_APPLOVIN_ENABLED
            if (_appLovinModule != null && _appLovinModule.IsShowingAd)
                return false;
#endif
            return _crossPromoModule != null
                && _crossPromoModule.TryShowMediationFallback(rewarded, onClose, onCTAClick, onRewarded);
        }
#else
        private bool TryShowCrossPromoVideo(Action onClose, Action onCTAClick) => false;
        private bool TryShowCrossPromoInterstitial(Action onClose, Action onCTAClick) => false;
        private bool TryShowCrossPromoRewarded(Action onClose, Action onCTAClick, Action onRewarded) => false;
        private bool TryShowCrossPromoFallback(bool rewarded, Action onClose, Action onCTAClick, Action onRewarded = null) => false;
#endif

#if AMZN_APPLOVIN_ENABLED
        /// <summary>Whether the mediation module is enabled, regardless of ad readiness.</summary>
        public bool IsMediationEnabled => _appLovinModule != null && _appLovinModule.Enabled;

        /// <summary>
        /// Отдаёт показ в медиацию. false — готового ad'а нет; тогда роутер пробует JSON
        /// сверх cap. MAX продолжает загрузку для следующего запроса.
        /// </summary>
        private bool TryShowMediationInterstitial(Action onClose)
        {
            if (_appLovinModule == null || !_appLovinModule.Enabled)
                return false;

            return _appLovinModule.ShowInterstitial(onClose);
        }

        private bool TryShowMediationRewarded(Action onClose, Action onRewarded)
        {
            if (_appLovinModule == null || !_appLovinModule.Enabled)
                return false;

            return _appLovinModule.ShowRewarded(onClose, onRewarded);
        }

        /// <summary>True when AppLovin has an interstitial loaded and ready to show.</summary>
        public bool IsMediationInterstitialReady =>
            _appLovinModule != null && _appLovinModule.Enabled && _appLovinModule.IsInterstitialReady;

        /// <summary>True when AppLovin has a rewarded ad loaded and ready to show.</summary>
        public bool IsMediationRewardedReady =>
            _appLovinModule != null && _appLovinModule.Enabled && _appLovinModule.IsRewardedReady;

        /// <summary>
        /// Moves the native AppLovin MAX banner to another screen anchor. The default comes
        /// from SDK Settings → AppLovin → Banner Position. Applies immediately if the MAX
        /// banner is on screen, otherwise the next time it appears. The cross-promo banner
        /// is Unity UI and stays where its RectTransform puts it.
        /// </summary>
        public void SetAppLovinBannerPosition(AppLovinBannerPosition position)
        {
            if (_appLovinModule == null)
                return;

            _appLovinModule.SetBannerPosition(position);
        }

        /// <summary>Current screen anchor of the native AppLovin MAX banner.</summary>
        public AppLovinBannerPosition AppLovinBannerPosition =>
            _appLovinModule != null ? _appLovinModule.BannerPosition : AppLovinBannerPosition.BottomCenter;
#else
        public void SetAppLovinBannerPosition(AppLovinBannerPosition position) { }
        public AppLovinBannerPosition AppLovinBannerPosition => AppLovinBannerPosition.BottomCenter;
        public bool IsMediationEnabled => false;
        private bool TryShowMediationInterstitial(Action onClose) => false;
        private bool TryShowMediationRewarded(Action onClose, Action onRewarded) => false;
        public bool IsMediationInterstitialReady => false;
        public bool IsMediationRewardedReady => false;
#endif

#if AMZN_CROSSPROMO_ENABLED
        /// <summary>True if a video promo overlay is currently visible.</summary>
        public bool IsVideoPromoVisible => _crossPromoModule.IsVideoPromoVisible;

        /// <summary>True when a cross-promo video is preloaded and ready to play instantly.</summary>
        public bool IsVideoReady => _crossPromoModule.IsVideoReady;

        /// <summary>
        /// True while cross-promo still has creatives left to serve: the remote config was
        /// delivered AND at least one creative is available. Caps apply only while mediation
        /// is enabled. Goes false once every creative is capped out — that is the hand-off point
        /// to mediation. A config that never arrived does NOT report false here: that is a
        /// transient network problem the background refetch recovers from.
        /// </summary>
        public bool IsCrossPromoFilled => _crossPromoModule != null && _crossPromoModule.HasFill;

        /// <summary>
        /// True when the next creative is actually sitting in the on-disk cache, so the show
        /// starts without buffering. Diagnostic signal for debug / QA builds — do NOT gate ad
        /// display on it: if the device cache is unavailable it stays false forever and ads
        /// would stop entirely. Use <see cref="IsVideoReady"/> for that.
        /// </summary>
        public bool IsPreloadedVideoCached => _crossPromoModule.IsPreloadedVideoCached;

        /// <summary>
        /// Time.realtimeSinceStartup when the next creative's download was requested, or -1 if
        /// it hasn't been requested this session. Pair it with <see cref="IsPreloadedVideoCached"/>
        /// to measure how long the download actually took: the preload starts when the previous
        /// ad's video ENDS, not when the user closes it, so timing from the close (or from the
        /// moment the previous creative was consumed) also counts the whole playback.
        /// </summary>
        public float LastPreloadRequestedRealtime => _crossPromoModule.LastPreloadRequestedRealtime;

        /// <summary>
        /// Safety hook: ensures the next-video preload is alive and warmed up. No-op if a
        /// preload is already healthy. Intended to be called on scene transitions to
        /// recover from rare cases where the preload was lost mid-flight.
        /// </summary>
        public void RefreshPreloadIfStale()
        {
            if (_crossPromoModule == null || !_crossPromoModule.Enabled) return;
            _crossPromoModule.RefreshPreloadIfStale();
        }

        /// <summary>
        /// Supplies cross-promo banner callbacks: onClose and the no-ads predicate. The
        /// predicate is re-checked on every rotation tick; calling this again forces an
        /// immediate visibility re-evaluation (use it from IAP entitlement listeners).
        /// Intentionally not gated on Enabled: the banner binds to the module regardless,
        /// so the predicate must reach it even when cross-promo is turned off.
        /// </summary>
        public void SetCrossPromoBannerFuncs(Action onClose, Func<bool> isNoAds)
        {
            if (_crossPromoModule == null)
                return;

            _crossPromoModule.SetBannerFuncs(onClose, isNoAds);
        }

        /// <summary>
        /// Master switch of the banner slot. <c>false</c> hides both the cross-promo banner
        /// and the native AppLovin MAX banner in every scene; <c>true</c> lets them back.
        /// Use it for screens where no banner may appear: the MAX banner is a native view
        /// drawn above all Unity UI, so covering it with a popup does not hide it.
        /// The state survives scene changes. Default: enabled.
        /// </summary>
        public void SetCrossPromoBannerEnabled(bool enabled)
        {
            if (_crossPromoModule == null)
                return;

            _crossPromoModule.SetBannerEnabled(enabled);
        }

        /// <summary>False after <see cref="SetCrossPromoBannerEnabled"/>(false).</summary>
        public bool IsCrossPromoBannerEnabled =>
            _crossPromoModule == null || _crossPromoModule.BannerEnabled;

        /// <summary>
        /// Allows or forbids replacing the cross-promo banner with the AppLovin MAX banner
        /// once every cross-promo creative has exhausted its cap. <c>false</c> keeps the
        /// cross-promo banner. The default comes from SDK Settings → AppLovin → Banner
        /// Fallback. Does not affect interstitial and rewarded mediation.
        /// </summary>
        public void SetAppLovinBannerFallbackEnabled(bool enabled)
        {
            if (_crossPromoModule == null)
                return;

            _crossPromoModule.SetAppLovinBannerFallbackEnabled(enabled);
        }

        /// <summary>Whether the banner may switch to AppLovin MAX after the caps are exhausted.</summary>
        public bool IsAppLovinBannerFallbackEnabled =>
            _crossPromoModule != null && _crossPromoModule.AppLovinBannerFallbackEnabled;

        /// <summary>
        /// Switches one banner provider on or off, leaving the other as it is.
        /// <list type="bullet">
        /// <item><see cref="BannerProvider.CrossPromo"/> off: the cross-promo creative is never
        /// shown; the AppLovin MAX banner takes the slot right away, without waiting for the
        /// cross-promo caps. Without MAX (module off, no banner ad unit, no fill) the slot
        /// stays empty.</item>
        /// <item><see cref="BannerProvider.AppLovin"/> off: only the cross-promo creative is
        /// shown; same as <see cref="SetAppLovinBannerFallbackEnabled"/>(false).</item>
        /// </list>
        /// Both off hides the slot, like <see cref="SetCrossPromoBannerEnabled"/>(false).
        /// <see cref="BannerProvider.None"/> is ignored. The state survives scene changes.
        /// </summary>
        public void SetBannerProviderEnabled(BannerProvider provider, bool enabled)
        {
            if (_crossPromoModule == null)
                return;

            _crossPromoModule.SetBannerProviderEnabled(provider, enabled);
        }

        /// <summary>Whether the given provider may appear in the banner slot.</summary>
        public bool IsBannerProviderEnabled(BannerProvider provider) =>
            _crossPromoModule != null && _crossPromoModule.IsBannerProviderEnabled(provider);

        /// <summary>
        /// What occupies the banner slot right now: nothing, the cross-promo creative, or the
        /// native AppLovin MAX banner (reported once MAX actually has an ad on screen).
        /// </summary>
        public BannerProvider CurrentBannerProvider =>
            _crossPromoModule != null ? _crossPromoModule.CurrentBannerProvider : BannerProvider.None;

        /// <summary>
        /// Raised when <see cref="CurrentBannerProvider"/> changes. Use it to move game UI
        /// away from the banner that is about to be drawn.
        /// </summary>
        public event Action<BannerProvider> OnBannerProviderChanged
        {
            add => CrossPromoModule.OnBannerProviderChanged += value;
            remove => CrossPromoModule.OnBannerProviderChanged -= value;
        }
#else
        public bool IsVideoPromoVisible => false;
        public bool IsVideoReady => false;
        public bool IsCrossPromoFilled => false;
        public bool IsPreloadedVideoCached => false;
        public float LastPreloadRequestedRealtime => -1f;
        public void RefreshPreloadIfStale() { }
        public void SetCrossPromoBannerFuncs(Action onClose, Func<bool> isNoAds) { }
        public void SetCrossPromoBannerEnabled(bool enabled) { }
        public bool IsCrossPromoBannerEnabled => false;
        public void SetAppLovinBannerFallbackEnabled(bool enabled) { }
        public bool IsAppLovinBannerFallbackEnabled => false;
        public void SetBannerProviderEnabled(BannerProvider provider, bool enabled) { }
        public bool IsBannerProviderEnabled(BannerProvider provider) => false;
        public BannerProvider CurrentBannerProvider => BannerProvider.None;
        public event Action<BannerProvider> OnBannerProviderChanged { add { } remove { } }
#endif

        #endregion

        #region Internet Connection

#if AMZN_INTERNETCONNECTION_ENABLED
        /// <summary>
        /// Runtime toggle for the internet connection checker. Disabling stops monitoring,
        /// hides the offline banner and restores the time scale if the module paused the game.
        /// Enabling (re)starts monitoring with the settings from the SDK config.
        /// </summary>
        public void SetInternetConnectionCheckerEnabled(bool enabled)
        {
            if (_internetConnectionModule == null)
                return;

            _internetConnectionModule.SetEnabled(enabled);
        }

        /// <summary>True while the connection checker is running (config-enabled and not disabled at runtime).</summary>
        public bool IsInternetConnectionCheckerEnabled =>
            _internetConnectionModule != null && _internetConnectionModule.Enabled;
#else
        public void SetInternetConnectionCheckerEnabled(bool enabled) { }
        public bool IsInternetConnectionCheckerEnabled => false;
#endif

        #endregion

        #region AppMetrica

#if AMZN_APPMETRICA_ENABLED
        // Проверка Initialized обязательна (ТЗ IAP-01): если AppMetrica упала на битом
        // ключе, исключение инициализации проглатывается в InitializeModules, Enabled
        // остаётся true — и каждый репорт бился бы о мёртвый модуль. null-гард — на случай
        // вызова до OnAwake (модуль ещё не привязан).
        public void ReportEventAppMetrica(string eventName, Dictionary<string, string> args)
        {
            if (_appMetricaModule == null || !_appMetricaModule.Enabled || !_appMetricaModule.Initialized)
                return;

            _appMetricaModule.ReportEvent(eventName, args);
        }

        public void ReportEventRawAppMetrica(string eventName, string jsonValue)
        {
            if (_appMetricaModule == null || !_appMetricaModule.Enabled || !_appMetricaModule.Initialized)
                return;

            _appMetricaModule.ReportEventRaw(eventName, jsonValue);
        }
#else
        public void ReportEventAppMetrica(string eventName, Dictionary<string, string> args) { }
        public void ReportEventRawAppMetrica(string eventName, string jsonValue) { }
#endif
        
        #endregion
        
        #region Adjust

#if AMZN_ADJUST_ENABLED
        public void ReportEventAdjust(string token, Dictionary<string, string> args)
        {
            if (_adjustModule == null || !_adjustModule.Enabled)
                return;

            _adjustModule.ReportEvent(token, args);
        }
#else
        public void ReportEventAdjust(string token, Dictionary<string, string> args) { }
#endif

        #endregion

        #region Analytics

#if AMZN_ANALYTICS_ENABLED
        public void TrackAnalyticsImpression(string paidAppId) => TrackAnalyticsImpression(paidAppId, null);
        public void TrackAnalyticsImpression(string paidAppId, string placement) => _analyticsModule?.TrackImpression(paidAppId, placement);
        public void TrackAnalyticsClick(string paidAppId) => TrackAnalyticsClick(paidAppId, null);
        public void TrackAnalyticsClick(string paidAppId, string placement) => _analyticsModule?.TrackClick(paidAppId, placement);

        /// <summary>Показ рекламы из медиации (mediation_impression). Зовётся из AppLovinAnalytics
        /// по OnAdRevenuePaidEvent — там же, где известна выручка показа.</summary>
        public void TrackAnalyticsMediationImpression(
            string network, string adUnit, string placement, double revenue, string precision) =>
            _analyticsModule?.TrackMediationImpression(network, adUnit, placement, revenue, precision);

        /// <summary>Клик по рекламе из медиации (mediation_click).</summary>
        public void TrackAnalyticsMediationClick(string network, string adUnit, string placement) =>
            _analyticsModule?.TrackMediationClick(network, adUnit, placement);

        /// <summary>Связка device ↔ Amazon-покупатель (событие iap_link). Зовётся из
        /// InAppPurchaseModule по завершении полной сверки GetPurchaseUpdates.</summary>
        public void TrackAnalyticsIapLink(string amazonUserId, IReadOnlyList<string> receiptIds) =>
            _analyticsModule?.TrackIapLink(amazonUserId, receiptIds);

        public IEnumerator TrackAnalyticsClickRoutine(string paidAppId) => TrackAnalyticsClickRoutine(paidAppId, null);

        public IEnumerator TrackAnalyticsClickRoutine(string paidAppId, string placement)
        {
            if (_analyticsModule != null)
                yield return _analyticsModule.TrackClickRoutine(paidAppId, placement);
        }
#else
        public void TrackAnalyticsImpression(string paidAppId) => TrackAnalyticsImpression(paidAppId, null);
        public void TrackAnalyticsImpression(string paidAppId, string placement) { }
        public void TrackAnalyticsClick(string paidAppId) => TrackAnalyticsClick(paidAppId, null);
        public void TrackAnalyticsClick(string paidAppId, string placement) { }
        public void TrackAnalyticsMediationImpression(
            string network, string adUnit, string placement, double revenue, string precision) { }
        public void TrackAnalyticsMediationClick(string network, string adUnit, string placement) { }
        public void TrackAnalyticsIapLink(string amazonUserId, IReadOnlyList<string> receiptIds) { }
        public IEnumerator TrackAnalyticsClickRoutine(string paidAppId) => TrackAnalyticsClickRoutine(paidAppId, null);
        public IEnumerator TrackAnalyticsClickRoutine(string paidAppId, string placement) { yield break; }
#endif

        #endregion

        #region In-App Purchase

#if AMZN_IAP_ENABLED
        private bool IapReady => _inAppPurchaseModule != null && _inAppPurchaseModule.Enabled;

        /// <summary>Сервис поднят: можно вызывать BuyProduct. Состоянию прав верить рано —
        /// см. <see cref="IsIAPRestored"/>.</summary>
        public bool IsIAPInitialized => _inAppPurchaseModule != null && _inAppPurchaseModule.IsInitialized;

        /// <summary>Была успешная полная сверка с Amazon в этой сессии — состоянию можно верить.</summary>
        public bool IsIAPRestored => _inAppPurchaseModule != null && _inAppPurchaseModule.IsRestored;

        public DateTime IAPLastReconciliationUtc =>
            _inAppPurchaseModule != null ? _inAppPurchaseModule.LastReconciliationUtc : DateTime.MinValue;

        public void BuyProduct(string productId)
        {
            if (IapReady)
                _inAppPurchaseModule.BuyProduct(productId);
        }

        public bool IsSubscribed(string productId) =>
            IapReady && _inAppPurchaseModule.IsSubscribed(productId);

        public bool HasReceipt(string productId) =>
            IapReady && _inAppPurchaseModule.HasReceipt(productId);

        public bool HasEverPurchasedIAP(string productId) =>
            IapReady && _inAppPurchaseModule.HasEverPurchased(productId);

        /// <summary>Трёхзначное состояние права — для игр, которым важно отличать «не знаю» от «нет».</summary>
        public IapEntitlementState GetIAPEntitlementState(string productId) =>
            IapReady ? _inAppPurchaseModule.GetEntitlementState(productId) : IapEntitlementState.Unknown;

        public IapEntitlement GetIAPEntitlement(string productId) =>
            IapReady ? _inAppPurchaseModule.GetEntitlement(productId) : default;

        public void RestorePurchases(Action<bool> onComplete = null)
        {
            if (IapReady)
                _inAppPurchaseModule.RestorePurchases(onComplete);
            else
                onComplete?.Invoke(false);
        }

        /// <summary>Ручная пересверка прав с Amazon.</summary>
        public void RefreshIAPEntitlements()
        {
            if (IapReady)
                _inAppPurchaseModule.RefreshEntitlements();
        }

        /// <summary>Повтор инициализации IAP после сбоя (каталог, сервис).</summary>
        public void RetryIAPInitialize()
        {
            if (IapReady)
                _inAppPurchaseModule.RetryInitialize();
        }

        // События прав. Оба с доигрыванием последнего снимка поздним подписчикам.
        // Обработчик выдачи ОБЯЗАН быть идемпотентным и не начислять валюту: событие
        // приходит при каждом запуске (см. README модуля IAP).

        public void AddIAPEntitlementGrantedListener(Action<IapEntitlement> listener)
        {
            if (IapReady) _inAppPurchaseModule.AddEntitlementGrantedListener(listener);
        }

        public void RemoveIAPEntitlementGrantedListener(Action<IapEntitlement> listener)
        {
            if (IapReady) _inAppPurchaseModule.RemoveEntitlementGrantedListener(listener);
        }

        public void AddIAPEntitlementRevokedListener(Action<IapEntitlement> listener)
        {
            if (IapReady) _inAppPurchaseModule.AddEntitlementRevokedListener(listener);
        }

        public void RemoveIAPEntitlementRevokedListener(Action<IapEntitlement> listener)
        {
            if (IapReady) _inAppPurchaseModule.RemoveEntitlementRevokedListener(listener);
        }

        /// <summary>Начался новый оплаченный период подписки — игра начисляет награду за период (IAP-14).</summary>
        public void AddIAPPeriodStartedListener(Action<IapPeriodStarted> listener)
        {
            if (IapReady) _inAppPurchaseModule.AddPeriodStartedListener(listener);
        }

        public void RemoveIAPPeriodStartedListener(Action<IapPeriodStarted> listener)
        {
            if (IapReady) _inAppPurchaseModule.RemovePeriodStartedListener(listener);
        }

        public void SetIAPPurchaseCompleteCallback(Action<string> callback)
        {
            if (_inAppPurchaseModule != null)
                _inAppPurchaseModule.SetPurchaseCompleteCallback(callback);
        }

        public void SetIAPPurchaseFailedCallback(Action<string> callback)
        {
            if (_inAppPurchaseModule != null)
                _inAppPurchaseModule.SetPurchaseFailedCallback(callback);
        }

        /// <summary>
        /// Adds a purchase listener next to the single Set* callback. Several parts of a game
        /// can listen this way without replacing one another.
        /// </summary>
        public void AddIAPPurchaseCompleteCallback(Action<string> callback)
        {
            if (_inAppPurchaseModule != null)
                _inAppPurchaseModule.AddPurchaseCompleteCallback(callback);
        }

        public void RemoveIAPPurchaseCompleteCallback(Action<string> callback)
        {
            if (_inAppPurchaseModule != null)
                _inAppPurchaseModule.RemovePurchaseCompleteCallback(callback);
        }

        public void AddIAPPurchaseFailedCallback(Action<string> callback)
        {
            if (_inAppPurchaseModule != null)
                _inAppPurchaseModule.AddPurchaseFailedCallback(callback);
        }

        public void RemoveIAPPurchaseFailedCallback(Action<string> callback)
        {
            if (_inAppPurchaseModule != null)
                _inAppPurchaseModule.RemovePurchaseFailedCallback(callback);
        }

        /// <summary>
        /// Показать баннер подписки <paramref name="sku"/> с картинкой плейсмента
        /// <paramref name="placement"/> (SDK Settings → In-App Purchase → Subscription Banner).
        /// SKU не указан — включённые подписки из SDK Settings идут по кругу (уже оформленные
        /// пропускаются); плейсмент не указан — плейсменты подписки идут по кругу, у каждой
        /// подписки свой круг. Префаб выбирается по ориентации экрана, «купить» покупает SKU
        /// показанного баннера, крестик появляется через 4 с.
        ///
        /// Можно ли показывать, баннер решает сам по <see cref="IsSubscribed"/>: при активной
        /// подписке не показывается, а открытый закрывается, как только подписка стала активной.
        ///
        /// Возвращает false, если показа не будет: подписки уже активны, не настроены, нет
        /// картинок или уже открыт другой баннер. При true баннер показан или будет показан, как
        /// только станет известно состояние подписки, и <paramref name="onClosed"/> придёт ровно
        /// один раз: true — подписка активна (куплена из баннера или уже была), false — баннер
        /// закрыли без покупки или показ не состоялся.
        /// </summary>
        public bool ShowSubBanner(string sku = null, string placement = null, Action<bool> onClosed = null) =>
            IapReady && _inAppPurchaseModule.ShowSubscriptionBanner(sku, placement, onClosed);

        /// <summary>
        /// Показать баннер одной из перечисленных подписок: пары (SKU, плейсмент) идут по кругу
        /// между вызовами с тем же набором, уже оформленные подписки пропускаются. Плейсмент null —
        /// плейсменты этой подписки по кругу. Пустой набор — все включённые подписки.
        /// <code>sdk.ShowSubBanner(("vip_week", "noads"), ("vip_month", null));</code>
        /// Остальные правила — как у <see cref="ShowSubBanner(string, string, Action{bool})"/>.
        /// </summary>
        public bool ShowSubBanner(params (string sku, string placement)[] banners) =>
            ShowSubBanner((Action<bool>)null, banners);

        /// <summary>
        /// То же с колбэком закрытия: <paramref name="onClosed"/> стоит первым, потому что
        /// params-набор обязан быть последним параметром.
        /// <code>sdk.ShowSubBanner(subscribed => Resume(), ("vip_week", "noads"), ("vip_month", null));</code>
        /// </summary>
        public bool ShowSubBanner(Action<bool> onClosed, params (string sku, string placement)[] banners) =>
            IapReady && _inAppPurchaseModule.ShowSubscriptionBanner(banners, onClosed);

        /// <summary>Закрыть баннер подписки (onClosed придёт с false) и отменить ожидающий показа.</summary>
        public void HideSubBanner()
        {
            if (_inAppPurchaseModule != null)
                _inAppPurchaseModule.HideSubscriptionBanner();
        }

        /// <summary>Баннер подписки сейчас на экране.</summary>
        public bool IsSubBannerVisible =>
            _inAppPurchaseModule != null && _inAppPurchaseModule.IsSubscriptionBannerVisible;
#else
        public bool IsIAPInitialized => false;
        public bool IsIAPRestored => false;
        public DateTime IAPLastReconciliationUtc => DateTime.MinValue;
        public void BuyProduct(string productId) { }
        public bool IsSubscribed(string productId) => false;
        public bool HasReceipt(string productId) => false;
        public bool HasEverPurchasedIAP(string productId) => false;
        public IapEntitlementState GetIAPEntitlementState(string productId) => IapEntitlementState.Unknown;
        public IapEntitlement GetIAPEntitlement(string productId) => default;
        public void RestorePurchases(Action<bool> onComplete = null) { onComplete?.Invoke(false); }
        public void RefreshIAPEntitlements() { }
        public void RetryIAPInitialize() { }
        public void AddIAPEntitlementGrantedListener(Action<IapEntitlement> listener) { }
        public void RemoveIAPEntitlementGrantedListener(Action<IapEntitlement> listener) { }
        public void AddIAPEntitlementRevokedListener(Action<IapEntitlement> listener) { }
        public void RemoveIAPEntitlementRevokedListener(Action<IapEntitlement> listener) { }
        public void AddIAPPeriodStartedListener(Action<IapPeriodStarted> listener) { }
        public void RemoveIAPPeriodStartedListener(Action<IapPeriodStarted> listener) { }
        public void SetIAPPurchaseCompleteCallback(Action<string> callback) { }
        public void SetIAPPurchaseFailedCallback(Action<string> callback) { }
        public void AddIAPPurchaseCompleteCallback(Action<string> callback) { }
        public void RemoveIAPPurchaseCompleteCallback(Action<string> callback) { }
        public void AddIAPPurchaseFailedCallback(Action<string> callback) { }
        public void RemoveIAPPurchaseFailedCallback(Action<string> callback) { }
        public bool ShowSubBanner(string sku = null, string placement = null, Action<bool> onClosed = null) => false;
        public bool ShowSubBanner(params (string sku, string placement)[] banners) => false;
        public bool ShowSubBanner(Action<bool> onClosed, params (string sku, string placement)[] banners) => false;
        public void HideSubBanner() { }
        public bool IsSubBannerVisible => false;
#endif

        #endregion

        #region Mini-game hub

        // Mini-games sold as in-app products from cross-promo creatives and from the hub
        // screen. The game draws the hub and loads the games; the SDK sells them, remembers
        // what is owned and reports the funnel.

#if AMZN_CROSSPROMO_ENABLED && AMZN_IAP_ENABLED
        private IapHubCoordinator IapHub => _crossPromoModule != null ? _crossPromoModule.IapHub : null;

        /// <summary>What creatives of mini-games do this session: open the store or sell in-app.</summary>
        public IapHubArm IapHubArm => IapHubCoordinator.Arm;

        /// <summary>"iap_hub:iap" / "iap_hub:store", or null until the game has chosen.</summary>
        public string IapHubGroup => IapHubCoordinator.Group;

        /// <summary>
        /// The game's switch between the old cross-promo (Store: a creative opens the store
        /// page) and the new one (Iap: a creative with an IapSku sells its mini-game). Call it
        /// once the choice is known, every session; it may be called before the SDK is up.
        /// </summary>
        public void SetIapHubArm(IapHubArm arm)
        {
            if (_crossPromoModule != null)
                _crossPromoModule.SetIapHubArm(arm);
            else
                IapHubCoordinator.SetArm(arm);
        }

        /// <summary>The catalog is in the build and ownership is known. Until then nothing is sold.</summary>
        public bool IsIapHubCatalogReady => IapHub != null && IapHub.IsCatalogReady;

        /// <summary>The mini-games of the build settings, in their order there.</summary>
        public IReadOnlyList<MiniGameInfo> GetMiniGames() =>
            IapHub != null ? IapHub.GetMiniGames() : Array.Empty<MiniGameInfo>();

        /// <summary>The right to play is held, the offline grace included.</summary>
        public bool IsMiniGameOwned(string miniGameId) => IapHub != null && IapHub.IsOwned(miniGameId);

        public IReadOnlyList<string> GetOwnedMiniGames() =>
            IapHub != null ? IapHub.GetOwned() : Array.Empty<string>();

        /// <summary>Any mini-game was bought at least once: the hub icon belongs on the home screen.</summary>
        public bool HasEverPurchasedMiniGame => IapHub != null && IapHub.HasEverPurchasedAny;

        /// <summary>
        /// The UNLOCK button of the hub. <paramref name="onResult"/> is called exactly once on
        /// any outcome, Blocked and NoResponse included.
        /// </summary>
        public void BuyMiniGame(string miniGameId, Action<MiniGamePurchaseResult> onResult = null)
        {
            if (IapHub != null)
            {
                IapHub.BuyMiniGame(miniGameId, onResult);
                return;
            }

            onResult?.Invoke(new MiniGamePurchaseResult(miniGameId, null, MiniGamePurchaseOutcome.Blocked,
                null, null, IapHubCoordinator.HubPlacement, null, "not_ready"));
        }

        /// <summary>The hub screen became visible. For PostPurchase pass what was bought and its click id.</summary>
        public void TrackHubOpen(HubOpenSource source, string miniGameId = null, string clickId = null) =>
            IapHub?.TrackHubOpen(source, miniGameId, clickId);

        /// <summary>The player entered a mini-game: creatives shown inside it are tagged with it.</summary>
        public void EnterMiniGame(string miniGameId) => IapHub?.EnterMiniGame(miniGameId);

        public void ExitMiniGame() => IapHub?.ExitMiniGame();

        /// <summary>Null in the host game.</summary>
        public string CurrentMiniGame => IapHub?.CurrentMiniGame;

        /// <summary>A mini-game was bought: SuccessNew / ApprovedLater once per receipt, AlreadyOwned per tap.</summary>
        public void AddMiniGamePurchasedListener(Action<MiniGamePurchaseResult> listener) => IapHub?.AddPurchasedListener(listener);
        public void RemoveMiniGamePurchasedListener(Action<MiniGamePurchaseResult> listener) => IapHub?.RemovePurchasedListener(listener);

        /// <summary>Any outcome of a mini-game purchase, from any source.</summary>
        public void AddMiniGamePurchaseResultListener(Action<MiniGamePurchaseResult> listener) => IapHub?.AddResultListener(listener);
        public void RemoveMiniGamePurchaseResultListener(Action<MiniGamePurchaseResult> listener) => IapHub?.RemoveResultListener(listener);

        /// <summary>The set of open mini-games changed (purchase, reconcile, refund). Keep the handler idempotent.</summary>
        public void AddMiniGamesOwnedChangedListener(Action listener) => IapHub?.AddOwnedChangedListener(listener);
        public void RemoveMiniGamesOwnedChangedListener(Action listener) => IapHub?.RemoveOwnedChangedListener(listener);

        /// <summary>
        /// Editor and debug builds only: a purchase of a mini-game is answered by the game's own
        /// dialog (SKU, answer callback) instead of the store's. The journal, the events and the
        /// listeners run as for a real purchase. Null turns it off.
        /// </summary>
        public void SetMiniGameDebugPurchaseDialog(Action<string, Action<bool>> dialog) =>
            InAppPurchaseModule.DebugPurchaseDialog = dialog;

        /// <summary>Editor and debug builds only: forgets the purchases made through the debug dialog.</summary>
        public void DebugResetMiniGamePurchases() => InAppPurchaseModule.DebugResetPurchases();
#else
        public IapHubArm IapHubArm => IapHubArm.None;
        public string IapHubGroup => null;
        public void SetIapHubArm(IapHubArm arm) { }
        public bool IsIapHubCatalogReady => false;
        public IReadOnlyList<MiniGameInfo> GetMiniGames() => Array.Empty<MiniGameInfo>();
        public bool IsMiniGameOwned(string miniGameId) => false;
        public IReadOnlyList<string> GetOwnedMiniGames() => Array.Empty<string>();
        public bool HasEverPurchasedMiniGame => false;

        public void BuyMiniGame(string miniGameId, Action<MiniGamePurchaseResult> onResult = null) =>
            onResult?.Invoke(new MiniGamePurchaseResult(miniGameId, null, MiniGamePurchaseOutcome.Blocked,
                null, null, "hub", null, "iap_disabled"));

        public void TrackHubOpen(HubOpenSource source, string miniGameId = null, string clickId = null) { }
        public void EnterMiniGame(string miniGameId) { }
        public void ExitMiniGame() { }
        public string CurrentMiniGame => null;
        public void AddMiniGamePurchasedListener(Action<MiniGamePurchaseResult> listener) { }
        public void RemoveMiniGamePurchasedListener(Action<MiniGamePurchaseResult> listener) { }
        public void AddMiniGamePurchaseResultListener(Action<MiniGamePurchaseResult> listener) { }
        public void RemoveMiniGamePurchaseResultListener(Action<MiniGamePurchaseResult> listener) { }
        public void AddMiniGamesOwnedChangedListener(Action listener) { }
        public void RemoveMiniGamesOwnedChangedListener(Action listener) { }
        public void SetMiniGameDebugPurchaseDialog(Action<string, Action<bool>> dialog) { }
        public void DebugResetMiniGamePurchases() { }
#endif

        #endregion

        #region Private Members

        /// <summary>
        /// Опциональные модули не сериализуются в общем prefab: при снятии define их
        /// типы исчезают из Editor, и Unity повреждает layout prefab при реимпорте.
        /// Компоненты создаются только в конфигурации, где их assembly скомпилирована.
        /// </summary>
#if AMZN_ADJUST_ENABLED
        private void EnsureAdjustModule()
        {
            _adjustModule = GetComponent<AdjustModule>();
            if (_adjustModule == null)
                _adjustModule = gameObject.AddComponent<AdjustModule>();
        }
#endif

#if AMZN_APPMETRICA_ENABLED
        private void EnsureAppMetricaModule()
        {
            _appMetricaModule = GetComponent<AppMetricaModule>();
            if (_appMetricaModule == null)
                _appMetricaModule = gameObject.AddComponent<AppMetricaModule>();
        }
#endif

#if AMZN_CROSSPROMO_ENABLED
        private void EnsureCrossPromoModule()
        {
            _crossPromoModule = GetComponent<CrossPromoModule>();
            if (_crossPromoModule == null)
                _crossPromoModule = gameObject.AddComponent<CrossPromoModule>();
        }
#endif

#if AMZN_IAP_ENABLED
        private void EnsureInAppPurchaseModule()
        {
            _inAppPurchaseModule = GetComponent<InAppPurchaseModule>();
            if (_inAppPurchaseModule == null)
                _inAppPurchaseModule = gameObject.AddComponent<InAppPurchaseModule>();
        }
#endif

        private void EnsureOptionalPrefab(string resourcePath, string instanceName)
        {
            if (transform.Find(instanceName) != null)
                return;

            GameObject prefab = Resources.Load<GameObject>(resourcePath);
            if (prefab == null)
            {
                Debug.LogError($"[AMZNGoDSDK] Optional module prefab not found: Resources/{resourcePath}.");
                return;
            }

            GameObject instance = Instantiate(prefab, transform, false);
            instance.name = instanceName;
        }

#if AMZN_ANALYTICS_ENABLED
        private void EnsureAnalyticsModule()
        {
            if (_analyticsModule != null)
                return;

            _analyticsModule = GetComponent<AnalyticsModule>();
            if (_analyticsModule == null)
                _analyticsModule = gameObject.AddComponent<AnalyticsModule>();
        }

        /// <summary>
        /// Провайдер профиля игры для first_open (с 1.0.11, см. <see cref="GameProfile"/>). Сам ничего
        /// не читает: его один раз вызывает AnalyticsModule, когда first_open уходит (раз на установку),
        /// поэтому JNI к PackageManager не идёт на каждом запуске. Поля шлёт только включённый модуль:
        /// ресурсы FirebaseApp.androidlib остаются в APK и при выключенном Firebase. FirebaseApp,
        /// MaxSdk и AppMetrica не вызываются: на Fire нет Google Play services, а first_open не ждёт
        /// инициализации модулей.
        /// </summary>
        private static Func<GameProfile.Values> CreateGameProfileProvider(
            FirebaseSettingData firebaseSettings, AppMetricaSettingData appMetricaSettings, AppLovinSettingData appLovinSettings)
        {
            return () =>
            {
                var values = new GameProfile.Values();
#if AMZN_FIREBASE_ENABLED
                // Ресурсы, которые Firebase генерирует из google-services.json (google-services.xml).
                if (firebaseSettings != null && firebaseSettings.Enabled)
                {
                    values.FirebaseProjectId = AndroidAppInfo.GetStringResource("project_id");
                    values.FirebaseAppId = AndroidAppInfo.GetStringResource("google_app_id");
                }
#endif
#if AMZN_APPMETRICA_ENABLED
                if (appMetricaSettings != null && appMetricaSettings.Enabled)
                    values.AppMetricaKey = appMetricaSettings.Key;
#endif
#if AMZN_APPLOVIN_ENABLED
                if (appLovinSettings != null && appLovinSettings.Enabled)
                {
                    // AdMob App ID берём из манифеста, а не из SDK Settings: это то, что реально ушло в
                    // MAX (MAX пишет его только при установленном адаптере Google).
                    values.GoogleAppId = AndroidAppInfo.GetMetaDataString("com.google.android.gms.ads.APPLICATION_ID");
                    values.InterUnit = appLovinSettings.InterstitialAdUnitId;
                    values.RewardUnit = appLovinSettings.RewardedAdUnitId;
                    values.BannerUnit = appLovinSettings.BannerAdUnitId;
                }
#endif
                return values;
            };
        }
#endif

#if AMZN_APPLOVIN_ENABLED
        /// <summary>
        /// Компонент модуля добавляется в рантайме — как у Internet/Firebase/Analytics.
        /// Обёртка AppLovin появилась позже AmznGoDSDK.prefab, и ссылки на неё в префабе нет:
        /// без этого _appLovinModule остаётся null, Construct роняет OnAwake
        /// NullReferenceException'ом, и SDK не поднимается ЦЕЛИКОМ — вместе с кросс-промо,
        /// аналитикой и IAP (инцидент 2026-09-03: не работала ни одна кнопка тестового стенда).
        /// </summary>
        private void EnsureAppLovinModule()
        {
            if (_appLovinModule != null)
                return;

            _appLovinModule = GetComponent<AppLovinModule>();
            if (_appLovinModule == null)
                _appLovinModule = gameObject.AddComponent<AppLovinModule>();
        }
#endif

        private IEnumerator InitializeWhenReady(params ModuleBase[] modules)
        {
#if AMZN_INTERNETCONNECTION_ENABLED
            if (_internetConnectionModule != null && _internetConnectionModule.Enabled)
            {
                _internetConnectionModule.Initialize();
                if (!_internetConnectionModule.IsConnected)
                    yield return _internetConnectionModule.WaitUntilConnected();
            }
#endif

#if AMZN_FIREBASE_ENABLED && AMZN_ADJUST_ENABLED
            if (_adjustModule != null && _adjustModule.Enabled && _firebaseModule != null && _firebaseModule.IsRemoteConfigConfigured)
                yield return _firebaseModule.ResolveAdjustStartup(_adjustModule.ApplyStartupDecision);
#endif

            InitializeModules(modules);

#if AMZN_FIREBASE_ENABLED
            if (SdkMonetization.IsPending)
                yield return WaitForFirstMonetizationDecision();
#endif
            yield break;
        }

#if AMZN_FIREBASE_ENABLED
        /// <summary>
        /// Первый запуск установки: реклама и баннеры подписок ждут ответа Firebase, но не
        /// бесконечно. Поздний ответ всё равно применится через OnMonetizationResolved.
        /// </summary>
        private IEnumerator WaitForFirstMonetizationDecision()
        {
            float deadline = Time.realtimeSinceStartup + _firebaseModule.StartupDecisionTimeoutSeconds;
            while (SdkMonetization.IsPending && Time.realtimeSinceStartup < deadline)
                yield return null;

            if (!SdkMonetization.IsPending)
                yield break;

            Debug.LogWarning("[AMZNGoDSDK] Remote Config did not answer in time; ads and subscriptions are enabled.");
            SdkMonetization.Resolve(true);
        }
#endif

#if AMZN_INTERNETCONNECTION_ENABLED
        private void EnsureInternetConnectionModule()
        {
            if (_internetConnectionModule != null)
                return;

            _internetConnectionModule = GetComponent<InternetConnectionModule>();
            if (_internetConnectionModule == null)
                _internetConnectionModule = gameObject.AddComponent<InternetConnectionModule>();
        }
#endif

#if AMZN_FIREBASE_ENABLED
        private void EnsureFirebaseModule()
        {
            if (_firebaseModule != null)
                return;

            _firebaseModule = GetComponent<FirebaseModule>();
            if (_firebaseModule == null)
                _firebaseModule = gameObject.AddComponent<FirebaseModule>();
        }

        public bool IsFirebaseReady => _firebaseModule != null && _firebaseModule.IsInitialized;
        public bool IsFirebaseEnabled => _firebaseModule != null && _firebaseModule.Enabled;

        public bool IsFirebaseRemoteConfigReady => _firebaseModule != null && _firebaseModule.IsRemoteConfigReady;
        public void RegisterABTest(string testId, string defaultGroupName) => _firebaseModule?.RegisterTest(testId, defaultGroupName);
        public void RegisterABTestFeature(string testId, string groupName, Action feature) => _firebaseModule?.RegisterFeature(testId, groupName, feature);
        public void RunABTest(string testId) => _firebaseModule?.Run(testId);
        public void UnregisterABTestFeature(string testId, string groupName) => _firebaseModule?.UnregisterFeature(testId, groupName);
        public void RemoveABTest(string testId) => _firebaseModule?.RemoveTest(testId);
        public void ClearABTests() => _firebaseModule?.ClearAll();
        public bool TryGetABTestGroup(string testId, out string groupName)
        {
            groupName = null;
            return _firebaseModule != null && _firebaseModule.TryGetTestGroup(testId, out groupName);
        }

        public void LogFirebaseEvent(string eventName, Dictionary<string, string> parameters = null)
        {
            if (_firebaseModule == null || !_firebaseModule.Enabled)
                return;

            _firebaseModule.LogEvent(eventName, parameters);
        }

        public void RecordFirebaseException(Exception exception)
        {
            if (_firebaseModule == null || !_firebaseModule.Enabled)
                return;

            _firebaseModule.RecordException(exception);
        }

        public void LogFirebaseCrash(string message)
        {
            if (_firebaseModule == null || !_firebaseModule.Enabled)
                return;

            _firebaseModule.LogCrash(message);
        }
#else
        public bool IsFirebaseReady => false;
        public bool IsFirebaseEnabled => false;
        public bool IsFirebaseRemoteConfigReady => false;
        public void RegisterABTest(string testId, string defaultGroupName) { }
        public void RegisterABTestFeature(string testId, string groupName, Action feature) { }
        public void RunABTest(string testId) { }
        public void UnregisterABTestFeature(string testId, string groupName) { }
        public void RemoveABTest(string testId) { }
        public void ClearABTests() { }
        public bool TryGetABTestGroup(string testId, out string groupName) { groupName = null; return false; }
        public void LogFirebaseEvent(string eventName, Dictionary<string, string> parameters = null) { }
        public void RecordFirebaseException(Exception exception) { }
        public void LogFirebaseCrash(string message) { }
#endif

        private static int GetModulePriority(ModuleBase module)
        {
            // Adjust precedes Analytics attribution requests. With Remote Config enabled,
            // Firebase has already resolved the startup gate in InitializeWhenReady.
            switch (module.GetType().Name)
            {
                case "AdjustModule": return 0;
                case "AnalyticsModule": return 1;
                case "FirebaseModule": return 2;
                case "AppMetricaModule": return 3;
                // AppLovin до кросс-промо: MAX поднимается асинхронно и ему нужно время
                // прогреть interstitial/rewarded ДО того, как кросс-промо исчерпает капы
                // и первый же показ уйдёт в медиацию.
                case "AppLovinModule": return 4;
                case "CrossPromoModule": return 5;
                case "InAppPurchaseModule": return 6;
                default: return 100;
            }
        }

        private void InitializeModules(params ModuleBase[] modules)
        {
            foreach (var module in modules.OrderBy(GetModulePriority))
            {
                if (module == null)
                    continue;

                if (!module.Enabled)
                {
                    // Выключаем ТОЛЬКО компонент модуля, а не весь GameObject. Модули (в т.ч.
                    // Analytics) висят на общем host-объекте SDK на DontDestroyOnLoad; SetActive(false)
                    // на нём погасил бы вместе с ним ВСЕ остальные модули и убил их корутины.
                    module.enabled = false;
                    continue;
                }

                if (module.Initialized)
                    continue;

                try
                {
                    module.Initialize();
                    module.Initialized = true;
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[AMZNGoDSDK] Module {module.GetType().Name} initialization failed: {ex}");
                }
            }

            IsInitialized = true;
            SdkModuleRegistry.SdkInitialized = true;
            OnInitializationComplete?.Invoke();
        }
        
        #endregion
    }
}
