#if AMZN_APPLOVIN_ENABLED
using System;
using System.Collections;
using UnityEngine;

namespace AMZNGoDSDK.Runtime
{
    /// <summary>
    /// Обёртка над AppLovin MAX. Сам плагин в пакет SDK не входит и живёт отдельно
    /// (Assets/MaxSdk либо UPM-пакет) — по той же схеме, что модуль Firebase: здесь только
    /// тонкий адаптер под фасад AmznGoDSDKCore.
    /// <para>
    /// Модуль держит interstitial и rewarded ПРОГРЕТЫМИ с момента инициализации, а не
    /// подгружает их в момент запроса. Иначе переключение с кросс-промо на медиацию было бы
    /// рваным: кросс-промо исчерпывает капы посреди сессии, и первый же показ после этого
    /// упёрся бы в незагруженный ad unit.
    /// </para>
    /// </summary>
    public class AppLovinModule : ModuleBase
    {
        // Бэкофф ретраев из документации MAX: 2^n секунд с потолком 2^6 = 64с.
        private const int MaxRetryExponent = 6;
        private const string BannerPlacement = "banner";

        /// <summary>Стандартный размер MAX-баннера в dp, не в физических пикселях.</summary>
        public static Vector2 StandardBannerSizeDp => MaxSdkUtils.IsTablet()
            ? new Vector2(728f, 90f)
            : new Vector2(320f, 50f);

        private string _sdkKey;
        private string _interstitialAdUnitId;
        private string _rewardedAdUnitId;
        private string _bannerAdUnitId;
        private string _interstitialAdPlacement = AppLovinSettingData.DefaultInterstitialAdPlacement;
        private string _rewardedAdPlacement = AppLovinSettingData.DefaultRewardedAdPlacement;
        private bool _verboseLogging;

        private bool _sdkInitialized;
        private bool _sdkStartRequested;
        private bool _callbacksSubscribed;
        private bool _isInterstitialShowing;
        private bool _isRewardedShowing;
        private bool _bannerCreated;
        private bool _isBannerShowing;
        private bool _bannerLoaded;
        private AppLovinBannerPosition _bannerPosition = AppLovinBannerPosition.BottomCenter;

        private int _interstitialRetryAttempt;
        private int _rewardedRetryAttempt;
        private Coroutine _interstitialRetryCoroutine;
        private Coroutine _rewardedRetryCoroutine;

        // Колбэки текущего показа. Обнуляются ПЕРЕД вызовом, чтобы onClose не ушёл дважды
        // (MAX умеет прислать и display_failed, и hidden по одному и тому же показу).
        private Action _interstitialOnClose;
        private Action _rewardedOnClose;
        private Action _rewardedOnEarned;
        private bool _rewardEarned;

        /// <summary>SDK поднялся и ad unit'ы можно грузить.</summary>
        public bool IsInitialized => _sdkInitialized;

        /// <summary>Есть активный показ MAX, поверх которого нельзя открывать JSON-рекламу.</summary>
        public bool IsShowingAd => _isInterstitialShowing || _isRewardedShowing;

        /// <summary>Screen anchor of the native banner. Change it with <see cref="SetBannerPosition"/>.</summary>
        public AppLovinBannerPosition BannerPosition => _bannerPosition;

        /// <summary>The banner is requested to be on screen; its first ad may still be loading.</summary>
        public bool IsBannerShowing => _isBannerShowing;

        /// <summary>
        /// MAX has delivered at least one ad into the current banner view, so showing it draws
        /// something. False before the first load and after the view is destroyed.
        /// </summary>
        public bool IsBannerLoaded => _bannerCreated && _bannerLoaded;

        /// <summary>The native banner is on screen with an ad in it.</summary>
        public bool IsBannerVisible => _isBannerShowing && IsBannerLoaded;

        /// <summary>
        /// Interstitial загружен и готов к мгновенному показу. Роутер обязан проверять
        /// именно это перед тем, как отдавать показ в медиацию: незагруженный ad unit
        /// означает «фила MAX нет», и роутер может сразу перейти к JSON-фолбэку.
        /// </summary>
        public bool IsInterstitialReady =>
            _sdkInitialized
            && SdkMonetization.IsEnabled
            && !string.IsNullOrWhiteSpace(_interstitialAdUnitId)
            && MaxSdk.IsInterstitialReady(_interstitialAdUnitId);

        /// <summary>Rewarded загружен и готов к мгновенному показу.</summary>
        public bool IsRewardedReady =>
            _sdkInitialized
            && SdkMonetization.IsEnabled
            && !string.IsNullOrWhiteSpace(_rewardedAdUnitId)
            && MaxSdk.IsRewardedAdReady(_rewardedAdUnitId);

        public void Construct(bool enable, string sdkKey, string interstitialAdUnitId, string rewardedAdUnitId, bool verboseLogging)
        {
            Construct(enable, sdkKey, interstitialAdUnitId, rewardedAdUnitId, verboseLogging,
                AppLovinSettingData.DefaultInterstitialAdPlacement, AppLovinSettingData.DefaultRewardedAdPlacement);
        }

        public void Construct(bool enable, string sdkKey, string interstitialAdUnitId, string rewardedAdUnitId,
            bool verboseLogging, string interstitialAdPlacement, string rewardedAdPlacement)
        {
            Construct(enable, sdkKey, interstitialAdUnitId, rewardedAdUnitId, verboseLogging,
                interstitialAdPlacement, rewardedAdPlacement, null);
        }

        public void Construct(bool enable, string sdkKey, string interstitialAdUnitId, string rewardedAdUnitId,
            bool verboseLogging, string interstitialAdPlacement, string rewardedAdPlacement, string bannerAdUnitId)
        {
            Construct(enable, sdkKey, interstitialAdUnitId, rewardedAdUnitId, verboseLogging,
                interstitialAdPlacement, rewardedAdPlacement, bannerAdUnitId, AppLovinBannerPosition.BottomCenter);
        }

        public void Construct(bool enable, string sdkKey, string interstitialAdUnitId, string rewardedAdUnitId,
            bool verboseLogging, string interstitialAdPlacement, string rewardedAdPlacement, string bannerAdUnitId,
            AppLovinBannerPosition bannerPosition)
        {
            DestroyBanner();
            _bannerPosition = bannerPosition;
            Enabled = enable;
            _sdkKey = sdkKey;
            _interstitialAdUnitId = interstitialAdUnitId;
            _rewardedAdUnitId = rewardedAdUnitId;
            _bannerAdUnitId = bannerAdUnitId;
            _interstitialAdPlacement = AppLovinSettingData.NormalizeAdPlacement(
                interstitialAdPlacement, AppLovinSettingData.DefaultInterstitialAdPlacement);
            _rewardedAdPlacement = AppLovinSettingData.NormalizeAdPlacement(
                rewardedAdPlacement, AppLovinSettingData.DefaultRewardedAdPlacement);
            _verboseLogging = verboseLogging;

            Debug.Log($"[AppLovinModule] Construct() called. Enabled={enable}, " +
                      $"interstitial='{interstitialAdUnitId}', rewarded='{rewardedAdUnitId}', " +
                      $"banner='{bannerAdUnitId}', bannerPosition={bannerPosition}, verbose={verboseLogging}");
        }

        public override void Initialize()
        {
            if (!Enabled)
                return;

            if (string.IsNullOrWhiteSpace(_interstitialAdUnitId)
                && string.IsNullOrWhiteSpace(_rewardedAdUnitId)
                && string.IsNullOrWhiteSpace(_bannerAdUnitId))
            {
                Debug.LogError("[AppLovinModule] Не задан ни один ad unit id — медиация выключена. " +
                               "Заполни поля в AMZN GoD > SDK Settings > AppLovin.");
                Enabled = false;
                return;
            }

            SdkMonetization.Changed -= OnMonetizationChanged;
            SdkMonetization.Changed += OnMonetizationChanged;

            // Реклама выключена (или ответа Remote Config ещё не было): MAX не поднимаем вовсе,
            // чтобы сети медиации не инициализировались и не запрашивали объявления.
            if (!SdkMonetization.IsEnabled)
            {
                Debug.Log("[AppLovinModule] Реклама выключена через Remote Config — инициализация MAX отложена.");
                return;
            }

            StartMaxSdk();
        }

        private void StartMaxSdk()
        {
            if (_sdkStartRequested)
                return;

            _sdkStartRequested = true;
            SubscribeCallbacks();

            MaxSdk.SetVerboseLogging(_verboseLogging);

            // Ключ дублирует значение из AppLovin Integration Manager (AppLovinSettings).
            // Ставим его только если он задан в настройках SDK: пустая строка затёрла бы
            // рабочее значение из Integration Manager и уронила бы инициализацию.
            if (!string.IsNullOrWhiteSpace(_sdkKey))
                MaxSdk.SetSdkKey(_sdkKey);

            Debug.Log("[AppLovinModule] MaxSdk.InitializeSdk()...");
            MaxSdk.InitializeSdk();
        }

        private void OnMonetizationChanged(bool enabled)
        {
            if (!enabled)
            {
                HideBanner();
                return;
            }

            if (!_sdkStartRequested)
            {
                StartMaxSdk();
                return;
            }

            // Пока реклама была выключена, загрузки и ретраи не шли.
            LoadInterstitial();
            LoadRewarded();
        }

        public override void Cleanup()
        {
            SdkMonetization.Changed -= OnMonetizationChanged;
            DestroyBanner();
            UnsubscribeCallbacks();
            StopRetryCoroutines();
            _sdkInitialized = false;
            _sdkStartRequested = false;
            _isInterstitialShowing = false;
            _isRewardedShowing = false;
        }

        private void OnDisable()
        {
            HideBanner();
        }

        private void OnDestroy()
        {
            // Подписки на статические события MaxSdkCallbacks переживают уничтожение объекта
            // и утекли бы вместе со всем модулем: MAX продолжил бы дёргать колбэки уничтоженного
            // MonoBehaviour, а следующий экземпляр подписался бы вторым.
            Cleanup();

            _interstitialOnClose = null;
            _rewardedOnClose = null;
            _rewardedOnEarned = null;
        }

        #region Show

        /// <summary>
        /// Запрашивает показ баннера в позиции <see cref="BannerPosition"/>. true означает
        /// принятие запроса MAX, загрузка первого объявления может завершиться позже
        /// (см. <see cref="IsBannerLoaded"/>).
        /// </summary>
        public bool ShowBanner()
        {
            if (!Enabled || !SdkMonetization.IsEnabled || !_sdkInitialized || !isActiveAndEnabled
                || string.IsNullOrWhiteSpace(_bannerAdUnitId) || IsShowingAd)
                return false;

            if (_isBannerShowing)
                return true;

            if (!_bannerCreated)
            {
                var configuration = new MaxSdkBase.AdViewConfiguration(
                    ToMaxPosition(_bannerPosition))
                {
                    IsAdaptive = false
                };

                MaxSdk.CreateBanner(_bannerAdUnitId, configuration);
                // Без явной ширины в dp MAX растягивает баннер на весь экран.
                MaxSdk.SetBannerWidth(_bannerAdUnitId, StandardBannerSizeDp.x);
                MaxSdk.SetBannerPlacement(_bannerAdUnitId, BannerPlacement);
                _bannerCreated = true;
            }

            MaxSdk.ShowBanner(_bannerAdUnitId);
            MaxSdk.StartBannerAutoRefresh(_bannerAdUnitId);
            _isBannerShowing = true;
            return true;
        }

        /// <summary>Скрывает баннер и приостанавливает запросы новых объявлений.</summary>
        public void HideBanner()
        {
            if (!_bannerCreated || !_isBannerShowing)
                return;

            MaxSdk.HideBanner(_bannerAdUnitId);
            MaxSdk.StopBannerAutoRefresh(_bannerAdUnitId);
            _isBannerShowing = false;
        }

        /// <summary>
        /// Moves the native banner to another screen anchor. Applies immediately when the
        /// banner already exists, otherwise on its creation. Safe to call at any time.
        /// </summary>
        public void SetBannerPosition(AppLovinBannerPosition position)
        {
            if (_bannerPosition == position)
                return;

            _bannerPosition = position;
            if (_bannerCreated)
                MaxSdk.UpdateBannerPosition(_bannerAdUnitId, ToMaxPosition(position));
        }

        private static MaxSdkBase.AdViewPosition ToMaxPosition(AppLovinBannerPosition position)
        {
            switch (position)
            {
                case AppLovinBannerPosition.TopCenter: return MaxSdkBase.AdViewPosition.TopCenter;
                case AppLovinBannerPosition.BottomLeft: return MaxSdkBase.AdViewPosition.BottomLeft;
                case AppLovinBannerPosition.BottomRight: return MaxSdkBase.AdViewPosition.BottomRight;
                case AppLovinBannerPosition.TopLeft: return MaxSdkBase.AdViewPosition.TopLeft;
                case AppLovinBannerPosition.TopRight: return MaxSdkBase.AdViewPosition.TopRight;
                default: return MaxSdkBase.AdViewPosition.BottomCenter;
            }
        }

        private void DestroyBanner()
        {
            if (!_bannerCreated)
                return;

            HideBanner();
            MaxSdk.DestroyBanner(_bannerAdUnitId);
            _bannerCreated = false;
            _bannerLoaded = false;
        }

        /// <summary>
        /// Показывает interstitial. Возвращает false, если показывать нечего — тогда вызывающий
        /// сам решает, что делать с запросом (<paramref name="onClose"/> в этом случае НЕ дёргается,
        /// его вызовет роутер).
        /// </summary>
        public bool ShowInterstitial(Action onClose)
        {
            // Не «нет фила»: запроса к медиации не было, в аналитику ничего не уходит.
            if (!SdkMonetization.IsEnabled)
                return false;

            if (!Enabled || !IsInterstitialReady)
            {
                Debug.LogWarning($"[AppLovinModule] ShowInterstitial: нет готового ad'а (Enabled={Enabled}, initialized={_sdkInitialized}).");

                // Отказ репортим только при включённом модуле: у выключенного роутер сюда даже
                // не заходит, и событие означало бы несуществующий запрос к медиации.
                if (Enabled)
                    AppLovinAnalytics.ReportNoFill(_sdkInitialized, isRewarded: false);

                return false;
            }

            _interstitialOnClose = onClose;
            Debug.Log($"[AppLovinModule] ShowInterstitial('{_interstitialAdUnitId}')");

            // Запрос репортим ДО показа: если MAX не сумеет отрисовать, придёт display_failed,
            // и пара «запрос → ошибка» сойдётся. Отчёт после показа такую ошибку бы потерял.
            AppLovinAnalytics.ReportInterRequested();

            HideBanner();
            _isInterstitialShowing = true;
            MaxSdk.ShowInterstitial(_interstitialAdUnitId, _interstitialAdPlacement);
            return true;
        }

        /// <summary>
        /// Показывает rewarded. <paramref name="onRewarded"/> дёргается только если MAX прислал
        /// награду; порядок гарантирован — сначала onRewarded, потом onClose.
        /// </summary>
        public bool ShowRewarded(Action onClose, Action onRewarded)
        {
            if (!SdkMonetization.IsEnabled)
                return false;

            if (!Enabled || !IsRewardedReady)
            {
                Debug.LogWarning($"[AppLovinModule] ShowRewarded: нет готового ad'а (Enabled={Enabled}, initialized={_sdkInitialized}).");

                if (Enabled)
                    AppLovinAnalytics.ReportNoFill(_sdkInitialized, isRewarded: true);

                return false;
            }

            _rewardedOnClose = onClose;
            _rewardedOnEarned = onRewarded;
            _rewardEarned = false;
            Debug.Log($"[AppLovinModule] ShowRewarded('{_rewardedAdUnitId}')");

            AppLovinAnalytics.ReportRewardRequested();

            HideBanner();
            _isRewardedShowing = true;
            MaxSdk.ShowRewardedAd(_rewardedAdUnitId, _rewardedAdPlacement);
            return true;
        }

        #endregion

        #region Callbacks

        private void SubscribeCallbacks()
        {
            if (_callbacksSubscribed)
                return;

            MaxSdkCallbacks.OnSdkInitializedEvent += OnSdkInitialized;

            MaxSdkCallbacks.Interstitial.OnAdLoadedEvent += OnInterstitialLoaded;
            MaxSdkCallbacks.Interstitial.OnAdLoadFailedEvent += OnInterstitialLoadFailed;
            MaxSdkCallbacks.Interstitial.OnAdDisplayedEvent += OnInterstitialDisplayed;
            MaxSdkCallbacks.Interstitial.OnAdClickedEvent += OnInterstitialClicked;
            MaxSdkCallbacks.Interstitial.OnAdDisplayFailedEvent += OnInterstitialDisplayFailed;
            MaxSdkCallbacks.Interstitial.OnAdHiddenEvent += OnInterstitialHidden;

            // Impression-level revenue. Без этой подписки выручка показа не доезжает ни до
            // Adjust, ни до AppMetrica — ROAS и LTV по рекламе перестают считаться.
            MaxSdkCallbacks.Interstitial.OnAdRevenuePaidEvent += OnInterstitialRevenuePaid;

            MaxSdkCallbacks.Rewarded.OnAdLoadedEvent += OnRewardedLoaded;
            MaxSdkCallbacks.Rewarded.OnAdLoadFailedEvent += OnRewardedLoadFailed;
            MaxSdkCallbacks.Rewarded.OnAdDisplayedEvent += OnRewardedDisplayed;
            MaxSdkCallbacks.Rewarded.OnAdClickedEvent += OnRewardedClicked;
            MaxSdkCallbacks.Rewarded.OnAdDisplayFailedEvent += OnRewardedDisplayFailed;
            MaxSdkCallbacks.Rewarded.OnAdReceivedRewardEvent += OnRewardedReceivedReward;
            MaxSdkCallbacks.Rewarded.OnAdHiddenEvent += OnRewardedHidden;
            MaxSdkCallbacks.Rewarded.OnAdRevenuePaidEvent += OnRewardedRevenuePaid;

            MaxSdkCallbacks.Banner.OnAdLoadedEvent += OnBannerLoaded;
            MaxSdkCallbacks.Banner.OnAdLoadFailedEvent += OnBannerLoadFailed;
            MaxSdkCallbacks.Banner.OnAdClickedEvent += OnBannerClicked;
            MaxSdkCallbacks.Banner.OnAdRevenuePaidEvent += OnBannerRevenuePaid;

            _callbacksSubscribed = true;
        }

        private void UnsubscribeCallbacks()
        {
            if (!_callbacksSubscribed)
                return;

            MaxSdkCallbacks.OnSdkInitializedEvent -= OnSdkInitialized;

            MaxSdkCallbacks.Interstitial.OnAdLoadedEvent -= OnInterstitialLoaded;
            MaxSdkCallbacks.Interstitial.OnAdLoadFailedEvent -= OnInterstitialLoadFailed;
            MaxSdkCallbacks.Interstitial.OnAdDisplayedEvent -= OnInterstitialDisplayed;
            MaxSdkCallbacks.Interstitial.OnAdClickedEvent -= OnInterstitialClicked;
            MaxSdkCallbacks.Interstitial.OnAdDisplayFailedEvent -= OnInterstitialDisplayFailed;
            MaxSdkCallbacks.Interstitial.OnAdHiddenEvent -= OnInterstitialHidden;
            MaxSdkCallbacks.Interstitial.OnAdRevenuePaidEvent -= OnInterstitialRevenuePaid;

            MaxSdkCallbacks.Rewarded.OnAdLoadedEvent -= OnRewardedLoaded;
            MaxSdkCallbacks.Rewarded.OnAdLoadFailedEvent -= OnRewardedLoadFailed;
            MaxSdkCallbacks.Rewarded.OnAdDisplayedEvent -= OnRewardedDisplayed;
            MaxSdkCallbacks.Rewarded.OnAdClickedEvent -= OnRewardedClicked;
            MaxSdkCallbacks.Rewarded.OnAdDisplayFailedEvent -= OnRewardedDisplayFailed;
            MaxSdkCallbacks.Rewarded.OnAdReceivedRewardEvent -= OnRewardedReceivedReward;
            MaxSdkCallbacks.Rewarded.OnAdHiddenEvent -= OnRewardedHidden;
            MaxSdkCallbacks.Rewarded.OnAdRevenuePaidEvent -= OnRewardedRevenuePaid;

            MaxSdkCallbacks.Banner.OnAdLoadedEvent -= OnBannerLoaded;
            MaxSdkCallbacks.Banner.OnAdLoadFailedEvent -= OnBannerLoadFailed;
            MaxSdkCallbacks.Banner.OnAdClickedEvent -= OnBannerClicked;
            MaxSdkCallbacks.Banner.OnAdRevenuePaidEvent -= OnBannerRevenuePaid;

            _callbacksSubscribed = false;
        }

        private void OnSdkInitialized(MaxSdkBase.SdkConfiguration configuration)
        {
            _sdkInitialized = true;
            Debug.Log($"[AppLovinModule] SDK initialized. CountryCode={configuration.CountryCode}");

            LoadInterstitial();
            LoadRewarded();
        }

        private void OnInterstitialLoaded(string adUnitId, MaxSdkBase.AdInfo adInfo)
        {
            _interstitialRetryAttempt = 0;
            Debug.Log($"[AppLovinModule] Interstitial loaded: network='{adInfo.NetworkName}', revenue={adInfo.Revenue}");
        }

        private void OnInterstitialLoadFailed(string adUnitId, MaxSdkBase.ErrorInfo errorInfo)
        {
            Debug.LogWarning($"[AppLovinModule] Interstitial load failed: {errorInfo.Code} {errorInfo.Message}");
            ScheduleInterstitialRetry();
        }

        private void OnInterstitialDisplayed(string adUnitId, MaxSdkBase.AdInfo adInfo)
        {
            Debug.Log($"[AppLovinModule] Interstitial displayed: network='{adInfo.NetworkName}'");
            AppLovinAnalytics.ReportDisplayed(adInfo, isRewarded: false);
        }

        private void OnInterstitialClicked(string adUnitId, MaxSdkBase.AdInfo adInfo)
        {
            AppLovinAnalytics.ReportClicked(adInfo, isRewarded: false);
        }

        /// <summary>
        /// Выручка показа. MAX присылает событие один раз на показ, и это единственный источник
        /// impression-level revenue — ретранслируем его в трекеры как есть, без агрегации.
        /// </summary>
        private void OnInterstitialRevenuePaid(string adUnitId, MaxSdkBase.AdInfo adInfo)
        {
            AppLovinAnalytics.ReportAdRevenue(adInfo, isRewarded: false);
        }

        private void OnInterstitialDisplayFailed(string adUnitId, MaxSdkBase.ErrorInfo errorInfo, MaxSdkBase.AdInfo adInfo)
        {
            _isInterstitialShowing = false;
            Debug.LogWarning($"[AppLovinModule] Interstitial display failed: {errorInfo.Code} {errorInfo.Message}");
            AppLovinAnalytics.ReportDisplayFailed(errorInfo, adInfo, isRewarded: false);
            InvokeOnce(ref _interstitialOnClose);
            LoadInterstitial();
        }

        private void OnInterstitialHidden(string adUnitId, MaxSdkBase.AdInfo adInfo)
        {
            _isInterstitialShowing = false;
            Debug.Log("[AppLovinModule] Interstitial hidden");
            AppLovinAnalytics.ReportHidden(adInfo, isRewarded: false);
            InvokeOnce(ref _interstitialOnClose);
            LoadInterstitial();
        }

        private void OnRewardedLoaded(string adUnitId, MaxSdkBase.AdInfo adInfo)
        {
            _rewardedRetryAttempt = 0;
            Debug.Log($"[AppLovinModule] Rewarded loaded: network='{adInfo.NetworkName}', revenue={adInfo.Revenue}");
        }

        private void OnRewardedLoadFailed(string adUnitId, MaxSdkBase.ErrorInfo errorInfo)
        {
            Debug.LogWarning($"[AppLovinModule] Rewarded load failed: {errorInfo.Code} {errorInfo.Message}");
            ScheduleRewardedRetry();
        }

        private void OnRewardedDisplayed(string adUnitId, MaxSdkBase.AdInfo adInfo)
        {
            Debug.Log($"[AppLovinModule] Rewarded displayed: network='{adInfo.NetworkName}'");
            AppLovinAnalytics.ReportDisplayed(adInfo, isRewarded: true);
        }

        private void OnRewardedClicked(string adUnitId, MaxSdkBase.AdInfo adInfo)
        {
            AppLovinAnalytics.ReportClicked(adInfo, isRewarded: true);
        }

        private void OnRewardedRevenuePaid(string adUnitId, MaxSdkBase.AdInfo adInfo)
        {
            AppLovinAnalytics.ReportAdRevenue(adInfo, isRewarded: true);
        }

        private void OnRewardedDisplayFailed(string adUnitId, MaxSdkBase.ErrorInfo errorInfo, MaxSdkBase.AdInfo adInfo)
        {
            _isRewardedShowing = false;
            Debug.LogWarning($"[AppLovinModule] Rewarded display failed: {errorInfo.Code} {errorInfo.Message}");
            AppLovinAnalytics.ReportDisplayFailed(errorInfo, adInfo, isRewarded: true);
            _rewardedOnEarned = null;   // награды не было — колбэк награды не должен пережить показ
            InvokeOnce(ref _rewardedOnClose);
            LoadRewarded();
        }

        private void OnRewardedReceivedReward(string adUnitId, MaxSdkBase.Reward reward, MaxSdkBase.AdInfo adInfo)
        {
            _rewardEarned = true;
            Debug.Log($"[AppLovinModule] Reward received: {reward.Amount} {reward.Label}");
            AppLovinAnalytics.ReportRewardEarned(reward, adInfo);
        }

        private void OnRewardedHidden(string adUnitId, MaxSdkBase.AdInfo adInfo)
        {
            _isRewardedShowing = false;
            Debug.Log($"[AppLovinModule] Rewarded hidden (earned={_rewardEarned})");
            AppLovinAnalytics.ReportHidden(adInfo, isRewarded: true);

            // Награду отдаём ДО onClose: игра обычно закрывает свой UI по onClose и начисление
            // после этого прилетело бы в уже разобранный экран.
            if (_rewardEarned)
                InvokeOnce(ref _rewardedOnEarned);
            else
                _rewardedOnEarned = null;

            _rewardEarned = false;
            InvokeOnce(ref _rewardedOnClose);
            LoadRewarded();
        }

        private bool IsOwnBanner(string adUnitId) =>
            !string.IsNullOrWhiteSpace(_bannerAdUnitId)
            && string.Equals(adUnitId, _bannerAdUnitId, StringComparison.Ordinal);

        private void OnBannerLoaded(string adUnitId, MaxSdkBase.AdInfo adInfo)
        {
            if (!IsOwnBanner(adUnitId)) return;

            // A late callback for a view destroyed by Construct/Cleanup must not mark the
            // next view as loaded.
            if (!_bannerCreated) return;

            // The view keeps its last ad across hide/show and failed refreshes, so the flag
            // is cleared only together with the view.
            _bannerLoaded = true;
        }

        private void OnBannerLoadFailed(string adUnitId, MaxSdkBase.ErrorInfo errorInfo)
        {
            if (!IsOwnBanner(adUnitId)) return;
            AppLovinAnalytics.ReportBannerLoadFailed(adUnitId, errorInfo);
        }

        private void OnBannerClicked(string adUnitId, MaxSdkBase.AdInfo adInfo)
        {
            if (!IsOwnBanner(adUnitId)) return;
            AppLovinAnalytics.ReportBannerClicked(adInfo);
        }

        private void OnBannerRevenuePaid(string adUnitId, MaxSdkBase.AdInfo adInfo)
        {
            if (!IsOwnBanner(adUnitId)) return;
            // A refresh is a new impression. Do not gate on current visibility:
            // revenue for an already displayed ad may arrive after HideBanner.
            AppLovinAnalytics.ReportBannerRevenuePaid(adInfo);
        }

        /// <summary>
        /// Дёргает колбэк ровно один раз: сначала забирает ссылку и обнуляет поле, потом
        /// вызывает. MAX по одному показу может прислать и display_failed, и hidden.
        /// </summary>
        private static void InvokeOnce(ref Action callback)
        {
            var toInvoke = callback;
            callback = null;

            if (toInvoke == null)
                return;

            try
            {
                toInvoke.Invoke();
            }
            catch (Exception ex)
            {
                // Исключение из игрового колбэка не должно оборвать перезагрузку ad'а.
                Debug.LogError($"[AppLovinModule] Исключение в колбэке игры: {ex}");
            }
        }

        #endregion

        #region Load & retry

        private void LoadInterstitial()
        {
            if (!Enabled || !SdkMonetization.IsEnabled || !_sdkInitialized || string.IsNullOrWhiteSpace(_interstitialAdUnitId))
                return;

            MaxSdk.LoadInterstitial(_interstitialAdUnitId);
        }

        private void LoadRewarded()
        {
            if (!Enabled || !SdkMonetization.IsEnabled || !_sdkInitialized || string.IsNullOrWhiteSpace(_rewardedAdUnitId))
                return;

            MaxSdk.LoadRewardedAd(_rewardedAdUnitId);
        }

        private void ScheduleInterstitialRetry()
        {
            if (_interstitialRetryCoroutine != null)
                return;

            _interstitialRetryAttempt++;
            float delay = RetryDelaySeconds(_interstitialRetryAttempt);
            Debug.Log($"[AppLovinModule] Interstitial retry #{_interstitialRetryAttempt} через {delay}с");
            _interstitialRetryCoroutine = StartCoroutine(RetryAfter(delay, isInterstitial: true));
        }

        private void ScheduleRewardedRetry()
        {
            if (_rewardedRetryCoroutine != null)
                return;

            _rewardedRetryAttempt++;
            float delay = RetryDelaySeconds(_rewardedRetryAttempt);
            Debug.Log($"[AppLovinModule] Rewarded retry #{_rewardedRetryAttempt} через {delay}с");
            _rewardedRetryCoroutine = StartCoroutine(RetryAfter(delay, isInterstitial: false));
        }

        private static float RetryDelaySeconds(int attempt)
        {
            return Mathf.Pow(2f, Mathf.Min(MaxRetryExponent, attempt));
        }

        private IEnumerator RetryAfter(float delay, bool isInterstitial)
        {
            // Именно unscaled: игра может стоять на паузе с timeScale = 0, и обычный
            // WaitForSeconds не дотикал бы никогда.
            yield return new WaitForSecondsRealtime(delay);

            if (isInterstitial)
            {
                _interstitialRetryCoroutine = null;
                LoadInterstitial();
            }
            else
            {
                _rewardedRetryCoroutine = null;
                LoadRewarded();
            }
        }

        private void StopRetryCoroutines()
        {
            if (_interstitialRetryCoroutine != null)
            {
                StopCoroutine(_interstitialRetryCoroutine);
                _interstitialRetryCoroutine = null;
            }

            if (_rewardedRetryCoroutine != null)
            {
                StopCoroutine(_rewardedRetryCoroutine);
                _rewardedRetryCoroutine = null;
            }
        }

        #endregion
    }
}
#endif
