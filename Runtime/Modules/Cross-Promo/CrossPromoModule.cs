#if AMZN_CROSSPROMO_ENABLED
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.SceneManagement;
using static AMZNGoDSDK.Runtime.CrossPromoConfigurationManager;

namespace AMZNGoDSDK.Runtime
{
    public class CrossPromoModule : ModuleBase
    {
        public static CrossPromoModule Instance { get; private set; }

        public static event Action<PromosConfigurationInfo> OnConfigLoaded;
        public static event Action<Action, Func<bool>> OnBannerFuncsUpdated;

        [SerializeField] private CrossPromoConfigurationManager _configurationManager;
        [SerializeField] private CrossPromoVideoOverlay _videoOverlay;

        private string _configUrl;
        private string _defaultPromotedAppId;
        private PromosConfigurationInfo _crossPromoConfig;
        private Action _currentBannerOnClose;
        private Func<bool> _currentIsNoAds;
        private VideoPlayerBackend _videoBackend;
        private PromoConfiguration _preloadedConfig;
        private CrossPromoVideoPlayer _preloadPlayer;
        private CrossPromoExoNativeOverlay _exoOverlay;
        private PromoConfiguration _lastShownConfig;
        private string _lastShownTitleFromPrefs;
        private bool _firstWarmupTriggered;
        private Coroutine _initCoroutine;
        private Coroutine _showCoroutine;
        private Coroutine _configRetryCoroutine;
        private bool _configRetryRunning;

        // На смене сцены дёргаем подстраховочный re-warmup preload-плеера (на случай
        // если прогретое видео потерялось / отвалилось между показами). Throttle, чтобы
        // быстрые цепочки переходов (Menu→Level→Menu) не плодили лишнюю работу.
        private float _lastSceneReloadRefreshTime = -10f;
        private const float SceneReloadRefreshThrottleSeconds = 5f;

        // Ленивая дозагрузка конфига. Первый фетч может вернуться ПУСТЫМ, а не упасть:
        // FetchRemoteConfigAsync после всех своих попыток отдаёт пустой PromosConfigurationInfo,
        // поэтому таск завершается успешно, _crossPromoConfig становится не-null — и модуль
        // до конца сессии отвечает no_fill, хотя проблема была лишь в сети на старте.
        // Разброс интервала — чтобы клиенты не долбили CDN синхронно.
        private const float ConfigRetryMinSeconds = 10f;
        private const float ConfigRetryMaxSeconds = 15f;

        // Плейсменты аналитики. ShowVideoPromo() намеренно ходит под InterstitialPlacement:
        // отдельной воронки у него нет, а без плейсмента события не отправлялись бы вообще.
        private const string InterstitialPlacement = "interstitial";
        private const string RewardedPlacement = "rewarded";

        /// <summary>Debug override маршрутизации; не меняет cap, конфиг или PlayerPrefs.</summary>
        public bool DebugForceCapsExhausted { get; set; }

        private bool IsSimulatingExhaustedCaps
        {
            get
            {
#if AMZN_APPLOVIN_ENABLED
                if (!Enabled || !DebugForceCapsExhausted)
                    return false;

                var mediation = SdkModuleRegistry.Get<AppLovinModule>();
                return mediation != null && mediation.Enabled;
#else
                return false;
#endif
            }
        }

        public PromosConfigurationInfo LoadedConfig => _crossPromoConfig;

        /// <summary>True when a video is ready to play. For the UnityVideoPlayer backend this
        /// means a clip is preloaded for an instant swap; for the ExoPlayer backend (native
        /// overlay buffers on show) it means the remote config has at least one video.</summary>
        public bool IsVideoReady =>
            SdkMonetization.IsEnabled
            && (_videoBackend == VideoPlayerBackend.ExoPlayer
                ? (_crossPromoConfig?.Videos != null && _crossPromoConfig.Videos.Count > 0)
                : (_preloadPlayer != null && _preloadPlayer.IsPreloaded));

        /// <summary>
        /// Последний фетч конфига вернул хотя бы одно видео.
        /// <para>
        /// Проверять надо именно это, а не <c>_crossPromoConfig == null</c>: провалившийся
        /// фетч возвращает ПУСТОЙ конфиг, а не null и не ошибку, так что по null «не
        /// загружен» не отличить. И не текущий <c>Videos.Count</c>: его прореживают
        /// CheckVideosShowLimit / ApplyCooldownFilter / RemoveInstalledOrSelfPromo прямо
        /// по ходу сессии, а это уже «конфиг есть, но показывать нечего» — случай, который
        /// дозагрузкой не лечится.
        /// </para>
        /// </summary>
        private bool _configFetchReturnedVideos;

        /// <summary>
        /// Кросс-промо ещё может показать креатив: конфиг доехал И в пуле остался хотя бы
        /// один креатив, не выбравший свой cap. При отключённом AppLovin cap игнорируется.
        /// <para>
        /// Сигнал для роутера рекламы: false — показ уводится в медиацию AppLovin. Именно
        /// поэтому проверка составная. <c>_configFetchReturnedVideos</c> отсекает случай
        /// «конфиг не доехал» (провалившийся фетч возвращает ПУСТОЙ конфиг, а не ошибку) —
        /// это временная проблема сети, которую лечит фоновая дозагрузка, а не повод
        /// навсегда переключить приложение на медиацию.
        /// </para>
        /// <para>
        /// Не путать с <see cref="IsVideoReady"/>: тот про готовность конкретного ролика
        /// стартовать без буферизации, а не про наличие фила.
        /// </para>
        /// </summary>
        public bool HasFill =>
            SdkMonetization.IsEnabled
            && _configFetchReturnedVideos && !IsSimulatingExhaustedCaps && (_crossPromoConfig?.HasAvailableVideos() ?? false);

        // Баннер наследует тот же cap/master-флаг, что и interstitial/rewarded.
        // Отсутствие загруженного конфига не означает, что его cap уже исчерпан.
        internal bool ShouldUseAppLovinBanner =>
            CrossPromoBannerSlot.ShouldRouteToAppLovin(
                Enabled, AppLovinBannerFallbackEnabled, CrossPromoBannerCreativeEnabled,
                _configFetchReturnedVideos, HasFill);

        /// <summary>
        /// Whether the cross-promo creative may be shown in the banner slot. False leaves the
        /// slot to the AppLovin MAX banner alone (shown without waiting for the caps), or empty
        /// when MAX is not available. Independent of <see cref="BannerEnabled"/>.
        /// </summary>
        public bool CrossPromoBannerCreativeEnabled { get; private set; } = true;

        /// <summary>
        /// Master switch of the banner slot. False hides both the cross-promo creative and
        /// the native MAX banner in every scene until it is switched back on. Kept on the
        /// module so it survives scene changes and banner instances.
        /// </summary>
        public bool BannerEnabled { get; private set; } = true;

        private bool _coveredBySubscriptionBanner;

        /// <summary>
        /// Nothing on the SDK side forbids a banner right now: ads are allowed, the game keeps the
        /// slot on, and no fullscreen SDK screen is open.
        /// </summary>
        internal bool IsBannerSlotOpen =>
            SdkMonetization.IsEnabled && BannerEnabled && !_coveredBySubscriptionBanner && !IsVideoPromoVisible;

        /// <summary>
        /// Whether the banner may switch to AppLovin MAX once the cross-promo caps are
        /// exhausted. False keeps the cross-promo creative on screen.
        /// </summary>
        public bool AppLovinBannerFallbackEnabled { get; private set; } = true;

        /// <summary>What the banner slot shows right now, across all banner instances.</summary>
        public BannerProvider CurrentBannerProvider => _bannerSlot.Current;

        /// <summary>Raised when <see cref="CurrentBannerProvider"/> changes.</summary>
        public static event Action<BannerProvider> OnBannerProviderChanged;

        private readonly CrossPromoBannerSlot _bannerSlot = new CrossPromoBannerSlot();

        public Action CurrentBannerOnClose => _currentBannerOnClose;
        public Func<bool> CurrentIsNoAds => _currentIsNoAds;

        private void Awake()
        {
            // Если при загрузке сцены появился второй SDK-префаб, он НЕ должен захватывать
            // static Instance: иначе, уничтожаясь (AmznGoDSDKCore рушит дубликат), он в своём
            // OnDestroy занулит Instance у живого модуля — и весь трекинг молча умрёт до конца
            // сессии (клики в Adjust, клики на бэкенд, показы видео на бэкенд).
            if (Instance != null && Instance != this)
            {
                Debug.LogWarning("[CrossPromoModule] Duplicate instance in Awake — keeping the live Instance, skipping takeover.");
                return;
            }

            Instance = this;
#if AMZN_IAP_ENABLED
            IapHub = new IapHubCoordinator(this);
#endif

            // Подписка статичная — живёт всю сессию вне зависимости от того,
            // активен ли host-GO модуля (модуль на DontDestroyOnLoad-объекте SDK).
            // remove-then-add гарантирует отсутствие двойной подписки.
            SceneManager.sceneLoaded -= OnSceneLoadedRefreshPreload;
            SceneManager.sceneLoaded += OnSceneLoadedRefreshPreload;

            SdkMonetization.Changed -= OnMonetizationChanged;
            SdkMonetization.Changed += OnMonetizationChanged;
        }

        /// <summary>
        /// Баннеры и показы проверяют выключатель сами; здесь — только фоновая предзагрузка,
        /// которая при выключенной рекламе зря тратила бы трафик и декодер.
        /// </summary>
        private void OnMonetizationChanged(bool enabled)
        {
            if (!enabled)
            {
                DisposePreloadPlayer();
                _preloadedConfig = null;
                return;
            }

            if (Enabled && _initializeRequested)
                PreloadNextVideo();
        }

        // При каждой смене сцены тыкаем preload-плеер подстраховочным re-warmup'ом.
        // Если preload здоров — RefreshPreloadIfStale внутри сделает no-op. Throttle 5с
        // защищает от спама на быстрых переходах.
        private void OnSceneLoadedRefreshPreload(Scene scene, LoadSceneMode mode)
        {
            float sinceLast = Time.unscaledTime - _lastSceneReloadRefreshTime;
            if (sinceLast < SceneReloadRefreshThrottleSeconds)
            {
                Debug.Log($"[CrossPromoModule] OnSceneLoaded('{scene.name}'): refresh throttled ({sinceLast:F2}s < {SceneReloadRefreshThrottleSeconds}s).");
                return;
            }

            _lastSceneReloadRefreshTime = Time.unscaledTime;
            Debug.Log($"[CrossPromoModule] OnSceneLoaded('{scene.name}'): дёргаем RefreshPreloadIfStale (IsVideoReady={IsVideoReady}).");
            RefreshPreloadIfStale();
        }

        private void OnDestroy()
        {
            SceneManager.sceneLoaded -= OnSceneLoadedRefreshPreload;
            SdkMonetization.Changed -= OnMonetizationChanged;
            if (_initCoroutine != null) { StopCoroutine(_initCoroutine); _initCoroutine = null; }
            if (_showCoroutine != null) { StopCoroutine(_showCoroutine); _showCoroutine = null; }
            if (_configRetryCoroutine != null) { StopCoroutine(_configRetryCoroutine); _configRetryCoroutine = null; }
            _configRetryRunning = false;
            DisposePreloadPlayer();
            if (_exoOverlay != null)
            {
                Destroy(_exoOverlay.gameObject);
                _exoOverlay = null;
            }
#if AMZN_IAP_ENABLED
            IapHub?.Detach();
#endif
            if (Instance == this)
            {
                Instance = null;
                OnConfigLoaded = null;
                OnBannerFuncsUpdated = null;
                OnBannerProviderChanged = null;
                OnPromoPoolChanged = null;
            }
        }

        public void Construct(CrossPromoSettingData settings)
        {
            if (_configurationManager == null)
                _configurationManager = GetComponent<CrossPromoConfigurationManager>();
            if (_configurationManager == null)
                _configurationManager = gameObject.AddComponent<CrossPromoConfigurationManager>();

            Debug.Log($"[CrossPromoModule] Construct() called. Enabled={settings.Enabled}, ConfigUrl='{settings.ConfigUrl}', VideoBackend={settings.VideoBackend}");
            Enabled = settings.Enabled;
            _configUrl = settings.ConfigUrl;
            _videoBackend = settings.VideoBackend;
            _defaultPromotedAppId = settings.DefaultPromotedAppId;
        }

        private bool _initializeRequested;
        private bool _initRunning;

        // Cross-Promo через UnityVideoPlayer backend выводит звук видео по пути
        // VideoPlayer.audioOutputMode = Direct. Этот путь требует работающего Unity
        // Audio engine. Если в проекте стоит галка PlayerSettings → Audio → "Disable
        // Unity Audio" (типично для проектов на чистом FMOD/Wwise), Unity audio output
        // не инициализируется, и реклама проигрывается БЕЗ ЗВУКА — причём молча, без
        // единой ошибки. Это съедает дни на диагностику. Здесь ловим этот кейс заранее
        // и громко об этом сообщаем. ExoPlayer backend не затрагивается — у него свой
        // нативный AudioTrack, от Unity Audio не зависит.
        private void WarnIfUnityAudioDisabled()
        {
            if (_videoBackend != VideoPlayerBackend.UnityVideoPlayer)
                return;

            AudioConfiguration cfg = AudioSettings.GetConfiguration();

            // При выключенном Unity Audio движок не инициализируется и
            // GetConfiguration() возвращает обнулённый конфиг (dspBufferSize == 0,
            // sampleRate == 0). При включённом — там валидные значения
            // (dspBufferSize обычно 256/512/1024). Проверяем оба признака, чтобы
            // не словить ложное срабатывание.
            bool audioLikelyDisabled = cfg.dspBufferSize == 0 && cfg.sampleRate == 0;

            if (audioLikelyDisabled)
            {
                Debug.LogError(
                    "[CrossPromoModule] ВНИМАНИЕ: похоже, Unity Audio отключён " +
                    "(PlayerSettings → Audio → 'Disable Unity Audio'). С backend'ом " +
                    "UnityVideoPlayer видео-реклама будет проигрываться БЕЗ ЗВУКА — " +
                    "VideoPlayer.audioOutputMode=Direct требует инициализированный " +
                    "Unity Audio engine. Решение: либо снять 'Disable Unity Audio' в " +
                    "PlayerSettings, либо переключить VideoBackend на ExoPlayer (Android). " +
                    $"(AudioConfiguration: sampleRate={cfg.sampleRate}, dspBufferSize={cfg.dspBufferSize}, speakerMode={cfg.speakerMode})");
            }
            else
            {
                Debug.Log($"[CrossPromoModule] Unity Audio check OK: sampleRate={cfg.sampleRate}, dspBufferSize={cfg.dspBufferSize}, speakerMode={cfg.speakerMode}");
            }
        }

        public override void Initialize()
        {
            Debug.Log($"[CrossPromoModule] Initialize() called. Enabled={Enabled}, configUrl='{_configUrl}', videoBackend={_videoBackend}");
            WarnIfUnityAudioDisabled();
            DisposePreloadPlayer();

            // Повторный Initialize() начинает всё заново — старая дозагрузка не должна
            // пережить сброс и параллелить фетчи с новым init'ом.
            if (_configRetryCoroutine != null) { StopCoroutine(_configRetryCoroutine); _configRetryCoroutine = null; }
            _configRetryRunning = false;

            _crossPromoConfig = null;
            _configFetchReturnedVideos = false;
            _preloadedConfig = null;
            _firstWarmupTriggered = false;
            LastPreloadRequestedRealtime = -1f;
            _initializeRequested = true;
            _lastShownTitleFromPrefs = VideoCooldownRegistry.GetLastShownTitle();
            StartInitCoroutine();
        }

        private void StartInitCoroutine()
        {
            if (!isActiveAndEnabled) return;   // OnEnable will retry
#if AMZN_IAP_ENABLED
            if (_reconcileWatch == null && IapHub != null)
                _reconcileWatch = StartCoroutine(WatchFirstReconcile());
#endif
            if (_initRunning) return;
            _initRunning = true;
            _initCoroutine = StartCoroutine(InitCrossPromoModulesCorAsync());
        }

        private void OnEnable()
        {
            // If a prior deactivation killed the init coroutine mid-flight (config fetch
            // or preload), pick up where we left off on re-activation.
            if (!_initializeRequested) return;
            if (_crossPromoConfig == null)
            {
                StartInitCoroutine();
            }
            else if (_preloadPlayer == null || (!_preloadPlayer.IsPreloaded && !_preloadPlayer.IsLoading))
            {
                // Preload was lost while host was deactivated — restart it so the next
                // Show can swap instantly instead of loading from scratch.
                PreloadNextVideo();
            }

            // Дозагрузку конфига тоже могло погасить деактивацией. No-op, если конфиг уже есть
            // или если init выше перезапустился — он догрузит сам.
            EnsureConfigRetryRunning("host re-enabled");
        }

        private void OnDisable()
        {
            // StartCoroutine stops silently when the host GO is deactivated; the finally
            // block in InitCrossPromoModulesCorAsync may not run in that path. Reset the
            // guard here so OnEnable can legitimately restart the init.
            _initRunning = false;
#if AMZN_IAP_ENABLED
            _reconcileWatch = null;
#endif

            // Дозагрузка конфига гаснет вместе с host-объектом по той же причине — сбрасываем
            // флаг, иначе EnsureConfigRetryRunning навсегда счёл бы её живой.
            _configRetryRunning = false;
            _configRetryCoroutine = null;
        }

        private void OnApplicationFocus(bool hasFocus)
        {
            // Пользователь мог кликнуть промо, установить пейд и вернуться в донор —
            // перепрогоняем фильтр, чтобы следующий показ не рекламировал уже
            // установленное приложение и не оффер сам себя.
            // Публичный IP мог не резолвиться на старте (не было сети) — пробуем снова при
            // возврате фокуса, чтобы Adjust-ссылки получили ip_address.
            if (hasFocus && Enabled && string.IsNullOrEmpty(CrossPromoPublicIp.Value))
                StartCoroutine(CrossPromoPublicIp.Prefetch());

            if (!hasFocus || !Enabled || _crossPromoConfig == null) return;

            int before = _crossPromoConfig.PoolCount;
            Debug.Log($"[CrossPromoFilter] focus: running filter, ownPackage='{Application.identifier}', videos={before}");
            _crossPromoConfig.RemoveInstalledOrSelfPromo(Application.identifier);
            int after = _crossPromoConfig.PoolCount;
            Debug.Log($"[CrossPromoFilter] focus: done, videos {before} → {after}");
            if (before == after) return;

            // Если предзагруженное видео больше не разрешено, сбрасываем префилл и
            // подтягиваем следующее допустимое.
            DropStalePreload();
            RaisePromoPoolChanged();
        }

        private void DisposePreloadPlayer()
        {
            if (_preloadPlayer == null) return;

            _preloadPlayer.OnError -= HandlePreloadError;
            if (_preloadPlayer.gameObject != null)
                Destroy(_preloadPlayer.gameObject);
            _preloadPlayer = null;
        }

        private void HandlePreloadError(string error)
        {
            Debug.LogWarning($"[CrossPromoModule] Preload failed: {error}. Clearing preloaded config.");
            _preloadedConfig = null;
        }

        /// <summary>
        /// Подстраховочный перезапуск preload+warmup, если предзагруженного видео нет
        /// или оно "застряло" (не Preloaded и не IsLoading — то есть в ошибке или idle).
        /// Если preload здоров (или уже грузится) — no-op. Безопасно вызывать часто:
        /// внутренний guard не позволит дёргать дублирующую работу.
        /// </summary>
        public void RefreshPreloadIfStale()
        {
            if (!Enabled || !SdkMonetization.IsEnabled) return;
            if (_videoBackend != VideoPlayerBackend.UnityVideoPlayer) return;   // ExoPlayer: нет Unity-preload
            if (_crossPromoConfig == null) return;   // Init ещё не завершён

            // Не дёргаем preload, пока оверлей активен на экране. Иначе откроем
            // второй параллельный MediaCodec поверх живого — на MTK MT8169
            // (Amazon Fire) это deadlock'ит main-поток Unity. Оверлей живёт на
            // DontDestroyOnLoad, так что смена сцены может прилететь во время
            // показа промо.
            if (_videoOverlay != null && _videoOverlay.IsVisible)
            {
                Debug.Log("[CrossPromoModule] RefreshPreloadIfStale: overlay visible, skipping preload to avoid parallel MediaCodec.");
                return;
            }

            if (_preloadPlayer == null || (!_preloadPlayer.IsPreloaded && !_preloadPlayer.IsLoading))
            {
                Debug.Log("[CrossPromoModule] RefreshPreloadIfStale: preload missing/stale, restarting.");
                PreloadNextVideo();
            }
        }

        private IEnumerator InitCrossPromoModulesCorAsync()
        {
            Debug.Log("[CrossPromoModule] InitCrossPromoModulesCorAsync started");
            try
            {
                // Резолвим публичный IP заранее (fire-and-forget), чтобы к первому показу/клику
                // он уже был готов для ip_address в Adjust-ссылках.
                StartCoroutine(CrossPromoPublicIp.Prefetch());

                yield return LoadJson();
                Debug.Log($"[CrossPromoModule] LoadJson finished. _crossPromoConfig is {(_crossPromoConfig == null ? "NULL" : "set")}, Videos count = {_crossPromoConfig?.Videos?.Count ?? -1}");
                OnConfigLoaded?.Invoke(_crossPromoConfig);

                PreloadNextVideo();
            }
            finally
            {
                _initRunning = false;
            }

            // Стартовый фетч мог вернуться пустым (сеть легла) — тогда без этого модуль до
            // конца сессии отвечал бы no_fill. Вызов после finally: _initRunning уже сброшен,
            // иначе guard внутри отбил бы запуск.
            EnsureConfigRetryRunning("стартовый фетч не дал ни одного видео");
        }

        /// <summary>
        /// Запускает фоновую дозагрузку конфига, если тот так и не доехал. Идемпотентно:
        /// no_fill может прилетать на каждый запрос показа, но параллельные корутины не
        /// плодятся и частота запросов от этого не растёт.
        /// </summary>
        /// <summary>
        /// Публичный вход в фоновую дозагрузку конфига. Нужен роутеру рекламы: когда показ
        /// уходит в медиацию из-за отсутствия фила, кросс-промо больше не попадает в свой
        /// no_fill-путь и сам себя не подтолкнёт. Все проверки (конфиг уже доехал, ретрай уже
        /// идёт, модуль выключен) — внутри, вызывать безопасно сколько угодно раз.
        /// </summary>
        public void EnsureConfigRefresh(string reason)
        {
            EnsureConfigRetryRunning(reason);
        }

        private void EnsureConfigRetryRunning(string reason)
        {
            if (!Enabled) return;
            if (_configRetryRunning) return;
            if (_configFetchReturnedVideos) return;            // конфиг доехал; пусто — значит отфильтровано
            if (_initRunning) return;                          // основной init сам всё догрузит
            if (string.IsNullOrWhiteSpace(_configUrl)) return; // грузить неоткуда — ретрай бессмыслен
            if (!isActiveAndEnabled) return;                   // OnEnable перезапустит

            Debug.Log($"[CrossPromoModule] Config retry: старт (причина: {reason}).");
            _configRetryRunning = true;
            _configRetryCoroutine = StartCoroutine(RetryConfigLoadCoroutine());
        }

        private IEnumerator RetryConfigLoadCoroutine()
        {
            int attempt = 0;

            while (!_configFetchReturnedVideos)
            {
                // Пауза ПЕРЕД запросом, а не после: no_fill прилетает пачками, и без этого
                // первый же залп ушёл бы в сеть немедленно — то есть без троттлинга вовсе.
                float delay = UnityEngine.Random.Range(ConfigRetryMinSeconds, ConfigRetryMaxSeconds);
                yield return new WaitForSecondsRealtime(delay);

                if (!Enabled) break;

                attempt++;
                Debug.Log($"[CrossPromoModule] Config retry: попытка {attempt} (пауза была {delay:F1}s).");

                // LoadJson перезапишет _crossPromoConfig в любом случае, в том числе пустым
                // конфигом при неудаче. Здесь это безопасно: терять нечего — корутина крутится
                // только пока конфиг ни разу не доехал, и на первом же успехе выходит.
                yield return LoadJson();

                if (!_configFetchReturnedVideos) continue;

                Debug.Log($"[CrossPromoModule] Config retry: конфиг добран с попытки {attempt}, videos={_crossPromoConfig.Videos.Count}.");
                OnConfigLoaded?.Invoke(_crossPromoConfig);
                PreloadNextVideo();
            }

            _configRetryRunning = false;
            _configRetryCoroutine = null;
        }

        private IEnumerator LoadJson()
        {
            Debug.Log($"[CrossPromoModule] LoadJson() called. _configUrl='{_configUrl}'");

            if (string.IsNullOrWhiteSpace(_configUrl))
            {
                Debug.LogWarning("[CrossPromoModule] LoadJson: _configUrl is EMPTY — skipping config fetch!");
                yield break;
            }

            Debug.Log($"[CrossPromoModule] Starting FetchRemoteConfigAsync for URL: {_configUrl}");
            var operation = _configurationManager.FetchRemoteConfigAsync(_configUrl);

            float waitStart = Time.realtimeSinceStartup;
            while (!operation.IsCompleted)
            {
                yield return null;
            }
            float elapsed = Time.realtimeSinceStartup - waitStart;

            Debug.Log($"[CrossPromoModule] FetchRemoteConfigAsync completed in {elapsed:F2}s. Status={operation.Status}, IsCompletedSuccessfully={operation.IsCompletedSuccessfully}, IsFaulted={operation.IsFaulted}, IsCanceled={operation.IsCanceled}");

            if (operation.IsCompletedSuccessfully)
            {
                _crossPromoConfig = operation.Result;

                // Успешный таск ещё не значит успешный фетч: исчерпав свои попытки,
                // FetchRemoteConfigAsync отдаёт пустой конфиг обычным return'ом. Наличие
                // видео — единственный надёжный признак, что конфиг реально доехал.
                // Считаем ДО фильтра по владению и установленным: когда всё куплено или
                // установлено, конфиг всё равно доехал, и перезапрашивать его в цикле незачем.
                _configFetchReturnedVideos = _crossPromoConfig != null
                                             && _crossPromoConfig.ParsedVideoCount > 0;

                Debug.Log($"[CrossPromoModule] Config loaded OK. Videos={_crossPromoConfig?.Videos?.Count ?? 0}");

                if (_crossPromoConfig?.Videos != null)
                {
                    for (int i = 0; i < _crossPromoConfig.Videos.Count; i++)
                    {
                        var v = _crossPromoConfig.Videos[i];
                        Debug.Log($"[CrossPromoModule]   Video[{i}]: Title='{v.Title}', URL='{v.VideoUrl}', Weight={v.Weight}, cap={v.cap}, MaxShow={v.MaxShowCount}, limit={v.EffectiveShowLimit}, shown={PlayerPrefs.GetInt(v.Title ?? string.Empty, 0)}, Packages=[{string.Join(",", v.AppPackageName ?? new())}]");
                        CrossPromoAdjustTracking.LogConfigWarnings(v);
                    }
                }
            }
            else
            {
                Debug.LogError($"[CrossPromoModule] Remote config load FAILED. Exception: {operation.Exception}");
            }
        }

        public void SetBannerFuncs(Action onClose, Func<bool> isNoAds)
        {
            _currentBannerOnClose = onClose;
            _currentIsNoAds = isNoAds;
            OnBannerFuncsUpdated?.Invoke(onClose, isNoAds);
        }

        /// <summary>
        /// Shows or hides the whole banner slot (cross-promo and MAX). Banners poll this
        /// every frame, so the change is applied on the next frame.
        /// </summary>
        public void SetBannerEnabled(bool enabled)
        {
            if (BannerEnabled == enabled)
                return;

            BannerEnabled = enabled;
            Debug.Log($"[CrossPromoModule] Banner slot {(enabled ? "enabled" : "disabled")}.");
        }

        /// <summary>
        /// Called by the core while the fullscreen subscription banner is open: the native MAX
        /// banner would be drawn on top of it, and a covered creative would keep counting
        /// impressions. Separate from <see cref="BannerEnabled"/>, which belongs to the game.
        /// </summary>
        public void SetCoveredBySubscriptionBanner(bool covered) => _coveredBySubscriptionBanner = covered;

        /// <summary>
        /// Allows or forbids replacing the cross-promo banner with the MAX banner. Banners
        /// re-read it within a quarter of a second.
        /// </summary>
        public void SetAppLovinBannerFallbackEnabled(bool enabled)
        {
            if (AppLovinBannerFallbackEnabled == enabled)
                return;

            AppLovinBannerFallbackEnabled = enabled;
            Debug.Log($"[CrossPromoModule] AppLovin banner fallback {(enabled ? "enabled" : "disabled")}.");
        }

        /// <summary>
        /// Switches one banner provider on or off. <see cref="BannerProvider.CrossPromo"/>:
        /// the creative; <see cref="BannerProvider.AppLovin"/>: the MAX banner (same switch as
        /// <see cref="SetAppLovinBannerFallbackEnabled"/>). <see cref="BannerProvider.None"/>
        /// is ignored. Banners pick the change up within a quarter of a second.
        /// </summary>
        public void SetBannerProviderEnabled(BannerProvider provider, bool enabled)
        {
            switch (provider)
            {
                case BannerProvider.CrossPromo:
                    if (CrossPromoBannerCreativeEnabled == enabled)
                        return;

                    CrossPromoBannerCreativeEnabled = enabled;
                    Debug.Log($"[CrossPromoModule] Cross-promo banner creative {(enabled ? "enabled" : "disabled")}.");
                    break;

                case BannerProvider.AppLovin:
                    SetAppLovinBannerFallbackEnabled(enabled);
                    break;
            }
        }

        /// <summary>Whether the given provider may appear in the banner slot.</summary>
        public bool IsBannerProviderEnabled(BannerProvider provider)
        {
            switch (provider)
            {
                case BannerProvider.CrossPromo: return CrossPromoBannerCreativeEnabled;
                case BannerProvider.AppLovin: return AppLovinBannerFallbackEnabled;
                default: return false;
            }
        }

        /// <summary>Called by each banner instance when what it shows changes.</summary>
        internal void ReportBannerProvider(int bannerInstanceId, BannerProvider provider)
        {
            if (!_bannerSlot.Report(bannerInstanceId, provider))
                return;

            Debug.Log($"[CrossPromoModule] Banner provider → {_bannerSlot.Current}");

            try
            {
                OnBannerProviderChanged?.Invoke(_bannerSlot.Current);
            }
            catch (Exception ex)
            {
                // A throwing game listener must not break the banner's own update loop.
                Debug.LogError($"[CrossPromoModule] Exception in OnBannerProviderChanged listener: {ex}");
            }
        }

        #region IAP promo mode

        internal const string BannerPlacementName = "banner";

        /// <summary>Raised after the pool of creatives was re-filtered outside a config load.</summary>
        public static event Action OnPromoPoolChanged;

#if AMZN_IAP_ENABLED
        /// <summary>Sells mini-games from creatives and from the hub; null until Awake.</summary>
        public IapHubCoordinator IapHub { get; private set; }

        private Action _pendingReward;
        private Coroutine _reconcileWatch;
#endif

        /// <summary>True when a tap on this creative buys a mini-game instead of opening the store.</summary>
        public static bool IsIapPromo(PromoConfiguration config)
        {
#if AMZN_IAP_ENABLED
            var hub = Instance != null ? Instance.IapHub : null;
            return hub != null && hub.IsIapCreative(config);
#else
            return false;
#endif
        }

        /// <summary>
        /// True when the creative must not be shown because of its mini-game: it was bought at
        /// least once, or it cannot be sold right now (see <see cref="IapHubCoordinator"/>).
        /// </summary>
        public static bool IsBlockedIapPromo(PromoConfiguration config)
        {
#if AMZN_IAP_ENABLED
            var hub = Instance != null ? Instance.IapHub : null;
            return hub != null && hub.IsBlockedCreative(config);
#else
            return false;
#endif
        }

        /// <summary>
        /// What an impression or a click of this creative is reported under: "iap:&lt;id&gt;" for
        /// one that sells a mini-game, otherwise its first package. Never the default promoted
        /// app for a mini-game: that would mix it with the paid apps on the backend.
        /// </summary>
        public static string ResolvePaidAppId(PromoConfiguration config)
        {
            if (config == null)
                return null;

#if AMZN_IAP_ENABLED
            var hub = Instance != null ? Instance.IapHub : null;
            string iapId = hub?.GetIapPaidAppId(config);
            if (iapId != null)
                return iapId;
#endif
            return config.AppPackageName?.Count > 0 ? config.AppPackageName[0] : null;
        }

        /// <summary>The extra event fields of this creative; empty when there are none.</summary>
        public static CrossPromoEventContext BuildEventContext(PromoConfiguration config)
        {
#if AMZN_IAP_ENABLED
            var hub = Instance != null ? Instance.IapHub : null;
            if (hub != null)
                return hub.BuildCreativeContext(config);
#endif
            return default;
        }

        /// <summary>
        /// A tap on a creative that sells a mini-game: click, then purchase. False when the
        /// creative is an ordinary one and the caller should go on to the store.
        /// </summary>
        public static bool TryHandleIapClick(PromoConfiguration config, string placement)
        {
#if AMZN_IAP_ENABLED
            var hub = Instance != null ? Instance.IapHub : null;
            return hub != null && hub.HandleCreativeClick(config, placement);
#else
            return false;
#endif
        }

        /// <summary>
        /// Where a click on an ordinary creative leaves it: the store page. A creative that
        /// sells a mini-game never gets here (see <see cref="TryHandleIapClick"/>); if it does,
        /// the store is not opened for it.
        /// </summary>
        public static void OpenPromoTarget(PromoConfiguration config)
        {
            if (config == null)
                return;

            if (IsIapPromo(config))
            {
                Debug.LogError($"[CrossPromoModule] '{config.Title}' sells a mini-game: the store is not opened for it.");
                return;
            }

            if (!string.IsNullOrWhiteSpace(config.RedirectUrl))
                Application.OpenURL(config.RedirectUrl);
        }

#if AMZN_IAP_ENABLED
        /// <summary>
        /// Switches creatives that carry an <see cref="PromoConfiguration.IapSku"/> between
        /// "open the store page" (Store) and "buy the mini-game" (Iap). The game decides.
        /// </summary>
        public void SetIapHubArm(IapHubArm arm)
        {
            if (!IapHubCoordinator.SetArm(arm))
                return;

            // The filter only ever removes, and another arm may allow what this one hid.
            ReloadPromoPool("arm changed");
        }

        /// <summary>
        /// The purchase made from the video on screen went through: a rewarded video that has
        /// not played to the end still pays its reward, then the video closes.
        /// </summary>
        internal void CompleteShowAfterPurchase()
        {
            Action reward = _pendingReward;
            _pendingReward = null;

            try { reward?.Invoke(); }
            catch (Exception e) { Debug.LogError($"[CrossPromoModule] reward callback threw: {e}"); }

            HideVideoPromo();
        }

        internal void OnMiniGameOwnershipChanged() => RefreshPromoFilter();

        /// <summary>
        /// Fetches the config again and filters it afresh. For the changes the in-place filter
        /// cannot express: creatives that were hidden may be shown again.
        /// </summary>
        internal void ReloadPromoPool(string reason)
        {
            if (!Enabled || !_initializeRequested || !isActiveAndEnabled)
                return;

            if (_initRunning || _crossPromoConfig == null)
                return;   // the load in flight filters with the current state anyway

            Debug.Log($"[CrossPromoModule] Reloading the promo pool ({reason}).");
            StartCoroutine(ReloadPromoPoolRoutine());
        }

        private IEnumerator ReloadPromoPoolRoutine()
        {
            var operation = _configurationManager.FetchRemoteConfigAsync(_configUrl);

            while (!operation.IsCompleted)
                yield return null;

            // A failed reload keeps the pool that is already there.
            if (!operation.IsCompletedSuccessfully || operation.Result == null || operation.Result.ParsedVideoCount == 0)
            {
                Debug.LogWarning("[CrossPromoModule] Promo pool reload failed; keeping the current pool.");
                yield break;
            }

            _crossPromoConfig = operation.Result;
            _configFetchReturnedVideos = true;
            DisposePreloadPlayer();
            _preloadedConfig = null;
            OnConfigLoaded?.Invoke(_crossPromoConfig);
            PreloadNextVideo();
        }

        /// <summary>
        /// Ownership becomes known when the purchase history is read for the first time on this
        /// install, which may happen after the config was loaded and filtered.
        /// </summary>
        private IEnumerator WatchFirstReconcile()
        {
            var wait = new WaitForSecondsRealtime(1f);

            while (IapHub != null && !IapHub.TryAttach())
                yield return wait;

            if (IapHub == null)
                yield break;

            IapHub.RecoverKilledSession();

            if (IapHub.HasReconciled)
            {
                _reconcileWatch = null;
                yield break;
            }

            while (IapHub != null && !IapHub.HasReconciled)
                yield return wait;

            _reconcileWatch = null;
            ReloadPromoPool("purchase history read");
        }

        private void OnApplicationPause(bool paused) => IapHub?.OnApplicationPause(paused);
#endif

        /// <summary>
        /// Re-runs the ownership/installed filter over the loaded config. Call it when ownership
        /// changes: the purchase lands after the config was fetched, and the entitlement
        /// snapshot from the store may arrive later than the config too.
        /// </summary>
        public void RefreshPromoFilter()
        {
            if (!Enabled || _crossPromoConfig == null)
                return;

            int before = _crossPromoConfig.PoolCount;
            _crossPromoConfig.RemoveInstalledOrSelfPromo(Application.identifier);
            int after = _crossPromoConfig.PoolCount;
            Debug.Log($"[CrossPromoFilter] refresh: videos {before} → {after}");

            if (before == after)
                return;

            DropStalePreload();
            RaisePromoPoolChanged();
        }

        private static void RaisePromoPoolChanged()
        {
            try
            {
                OnPromoPoolChanged?.Invoke();
            }
            catch (Exception ex)
            {
                // A throwing listener must not break the filter that raised the event.
                Debug.LogError($"[CrossPromoModule] Exception in OnPromoPoolChanged listener: {ex}");
            }
        }

        /// <summary>Closes the video that is on screen, if any. The show's onClose still fires.</summary>
        public void HideVideoPromo()
        {
            if (_videoOverlay != null && _videoOverlay.IsVisible)
                _videoOverlay.Hide();

            if (_exoOverlay != null && _exoOverlay.IsVisible)
                _exoOverlay.Hide();
        }

        /// <summary>
        /// A creative that fell out of the pool may still be the one warmed up for the next
        /// show; dropping it lets the next allowed one be preloaded instead.
        /// </summary>
        private void DropStalePreload()
        {
            if (_preloadedConfig == null || _crossPromoConfig == null)
                return;

            if (_crossPromoConfig.Videos != null
                && _crossPromoConfig.Videos.Exists(v => v.Title == _preloadedConfig.Title))
                return;

            DisposePreloadPlayer();
            _preloadedConfig = null;
            PreloadNextVideo();
        }

        #endregion

        public void TrackImpression(string paidAppId) => TrackImpression(paidAppId, null);

        public void TrackImpression(string paidAppId, string placement)
        {
            var resolved = !string.IsNullOrEmpty(paidAppId) ? paidAppId : _defaultPromotedAppId;
            Debug.Log($"[CrossPromoModule] TrackImpression called, paidAppId={resolved ?? "null"}, placement={placement} → delegating to Analytics");
#if AMZN_ANALYTICS_ENABLED
            SdkModuleRegistry.Get<AnalyticsModule>()?.TrackImpression(resolved, placement);
#endif
        }

        /// <summary>Impression of a creative, with the fields a mini-game or a chosen arm adds.</summary>
        public void TrackImpression(PromoConfiguration config, string placement)
        {
            CrossPromoEventContext context = BuildEventContext(config);
            string paidAppId = ResolvePaidAppId(config);

            if (!context.HasValue)
            {
                TrackImpression(paidAppId, placement);
                return;
            }

            // Never the default promoted app here: a mini-game must not pass for a paid app.
            if (string.IsNullOrEmpty(paidAppId) && context.Mode != "iap")
                paidAppId = _defaultPromotedAppId;

            Debug.Log($"[CrossPromoModule] TrackImpression called, paidAppId={paidAppId ?? "null"}, placement={placement}, mode={context.Mode} → delegating to Analytics");
#if AMZN_ANALYTICS_ENABLED
            SdkModuleRegistry.Get<AnalyticsModule>()?.TrackImpression(paidAppId, placement, context);
#endif
        }

        /// <summary>Click on an ordinary creative; a mini-game click goes through <see cref="TryHandleIapClick"/>.</summary>
        public void TrackClick(PromoConfiguration config, string placement)
        {
            CrossPromoEventContext context = BuildEventContext(config);
            string paidAppId = ResolvePaidAppId(config);

            if (!context.HasValue)
            {
                TrackClick(paidAppId, placement);
                return;
            }

            if (string.IsNullOrEmpty(paidAppId))
                paidAppId = _defaultPromotedAppId;
#if AMZN_ANALYTICS_ENABLED
            SdkModuleRegistry.Get<AnalyticsModule>()?.TrackClick(paidAppId, placement, context);
#endif
        }

        /// <summary>Awaitable click on an ordinary creative, see <see cref="TrackClickRoutine(string, string)"/>.</summary>
        public IEnumerator TrackClickRoutine(PromoConfiguration config, string placement)
        {
            CrossPromoEventContext context = BuildEventContext(config);
            string paidAppId = ResolvePaidAppId(config);

            if (!context.HasValue)
            {
                yield return TrackClickRoutine(paidAppId, placement);
                yield break;
            }

            if (string.IsNullOrEmpty(paidAppId))
                paidAppId = _defaultPromotedAppId;
#if AMZN_ANALYTICS_ENABLED
            var analytics = SdkModuleRegistry.Get<AnalyticsModule>();
            if (analytics == null)
                yield break;
            yield return analytics.TrackClickRoutine(paidAppId, placement, context);
#endif
        }

        public void TrackClick(string paidAppId) => TrackClick(paidAppId, null);

        public void TrackClick(string paidAppId, string placement)
        {
            var resolved = !string.IsNullOrEmpty(paidAppId) ? paidAppId : _defaultPromotedAppId;
            Debug.Log($"[CrossPromoModule] TrackClick called, paidAppId={resolved ?? "null"}, placement={placement} → delegating to Analytics");
#if AMZN_ANALYTICS_ENABLED
            SdkModuleRegistry.Get<AnalyticsModule>()?.TrackClick(resolved, placement);
#endif
        }

        /// <summary>
        /// Awaitable-версия <see cref="TrackClick"/>: отправка клика на наш бэкенд, которую можно
        /// дождаться перед открытием стора. Живёт на модуле (он переживает закрытие оверлея),
        /// поэтому незавершённые ретраи не обрываются вместе с оверлеем.
        /// </summary>
        public IEnumerator TrackClickRoutine(string paidAppId) => TrackClickRoutine(paidAppId, null);

        public IEnumerator TrackClickRoutine(string paidAppId, string placement)
        {
            var resolved = !string.IsNullOrEmpty(paidAppId) ? paidAppId : _defaultPromotedAppId;
            Debug.Log($"[CrossPromoModule] TrackClickRoutine called, paidAppId={resolved ?? "null"}, placement={placement} → delegating to Analytics (awaited)");
#if AMZN_ANALYTICS_ENABLED
            var analytics = SdkModuleRegistry.Get<AnalyticsModule>();
            if (analytics == null)
                yield break;
            yield return analytics.TrackClickRoutine(resolved, placement);
#else
            yield break;
#endif
        }

        #region Interstitial

        /// <summary>
        /// Shows a cross-promo video as an interstitial ad.
        /// Identical to <see cref="ShowVideoPromo"/> but sends inter_requested / inter_displayed analytics.
        /// </summary>
        public void ShowInterstitial(Action onClose = null, Action onCTAClick = null)
        {
            if (!Enabled)
            {
                Debug.LogWarning("[CrossPromoModule] ShowInterstitial: module is DISABLED");
                onClose?.Invoke();
                return;
            }

            // Запрос считается внутри ShowVideoInternalCoroutine — уже ПОСЛЕ busy-проверки,
            // когда вызов настоящий (см. задачу «request только когда он настоящий»).
            _showCoroutine = StartCoroutine(ShowVideoInternalCoroutine(onClose, onCTAClick, InterstitialPlacement, onRewarded: null));
        }

        #endregion

        #region Rewarded

        /// <summary>
        /// Shows a cross-promo video as a rewarded ad.
        /// <paramref name="onRewarded"/> is called when the video completes (the user earns the reward).
        /// </summary>
        public void ShowRewarded(Action onClose = null, Action onCTAClick = null, Action onRewarded = null)
        {
            if (!Enabled)
            {
                Debug.LogWarning("[CrossPromoModule] ShowRewarded: module is DISABLED");
                onClose?.Invoke();
                return;
            }

            // Запрос считается внутри ShowVideoInternalCoroutine — уже ПОСЛЕ busy-проверки.
            _showCoroutine = StartCoroutine(ShowVideoInternalCoroutine(onClose, onCTAClick, RewardedPlacement, onRewarded));
        }

        #endregion

        #region Video Promo

        /// <summary>
        /// Shows a weighted-random video promo from the loaded configuration.
        /// Falls back to invoking <paramref name="onClose"/> immediately if no videos are available.
        ///
        /// <para>Аналитически это АЛИАС интерстишела: показ/клик/ошибка уходят в воронку
        /// <c>crosspromo_inter_*</c>. Отдельной воронки у этого API нет — без плейсмента события
        /// вообще никуда бы не отправлялись.</para>
        /// </summary>
        public void ShowVideoPromo(Action onClose = null, Action onCTAClick = null)
        {
            _showCoroutine = StartCoroutine(ShowVideoInternalCoroutine(onClose, onCTAClick, InterstitialPlacement, onRewarded: null));
        }

        /// <summary>
        /// Вызывается роутером только после отказа MAX принять показ. Игнорирует cap для
        /// этого запроса; остальные правила, callbacks и аналитика идут обычным путём.
        /// При false запрос остаётся у вызывающего кода, callbacks не вызываются.
        /// </summary>
        public bool TryShowMediationFallback(bool rewarded, Action onClose, Action onCTAClick, Action onRewarded)
        {
            if (!Enabled || !SdkMonetization.IsEnabled || !_configFetchReturnedVideos
                || !(_crossPromoConfig?.HasAvailableVideos(ignoreShowLimit: true) ?? false))
                return false;

            _showCoroutine = StartCoroutine(ShowVideoInternalCoroutine(onClose, onCTAClick,
                rewarded ? RewardedPlacement : InterstitialPlacement, onRewarded, ignoreShowLimit: true));
            return true;
        }

        /// <summary>Shows a specific video promo by <see cref="PromoConfiguration"/>.
        /// Routed through the same preload-aware path as the parameterless overload, so if the
        /// preloaded player happens to hold this config's URL, playback starts instantly.
        /// Аналитически — тоже алиас интерстишела (см. перегрузку без config).</summary>
        public void ShowVideoPromo(PromoConfiguration config, Action onClose = null, Action onCTAClick = null)
        {
            if (config == null)
            {
                Debug.LogWarning("[CrossPromoModule] ShowVideoPromo: config is null.");
                onClose?.Invoke();
                return;
            }

            _showCoroutine = StartCoroutine(ShowVideoInternalCoroutine(onClose, onCTAClick, InterstitialPlacement, onRewarded: null, forcedConfig: config));
        }

        /// <summary>Returns true if a video overlay is currently being shown.</summary>
        public bool IsVideoPromoVisible =>
            (_videoOverlay != null && _videoOverlay.IsVisible)
            || (_exoOverlay != null && _exoOverlay.IsVisible);

        private IEnumerator ShowVideoInternalCoroutine(Action onClose, Action onCTAClick, string placement, Action onRewarded, PromoConfiguration forcedConfig = null, bool ignoreShowLimit = false)
        {
            if (!Enabled)
            {
                Debug.LogWarning("[CrossPromoModule] ShowVideoInternal: module is DISABLED");
                onClose?.Invoke();
                yield break;
            }

            // Единственная точка входа всех показов видео, поэтому прямые вызовы модуля тоже здесь.
            if (!SdkMonetization.IsEnabled)
            {
                Debug.Log("[CrossPromoModule] ShowVideoInternal: ads are switched off by Remote Config.");
                // Rewarded (onRewarded задан только у него) выдаёт награду без показа, как и фасад.
                try { onRewarded?.Invoke(); }
                catch (Exception exception) { Debug.LogException(exception); }
                onClose?.Invoke();
                yield break;
            }

            if (IsVideoPromoVisible)
            {
                Debug.LogWarning("[CrossPromoModule] ShowVideoInternal: another video promo is already visible, ignoring.");
                // Реклама уже на экране — это НЕ ошибка показа и запрос для неё не считается.
                if (placement == InterstitialPlacement || placement == RewardedPlacement)
                    CrossPromoAnalytics.ReportRejectedBusy(placement);
                onClose?.Invoke();
                yield break;
            }

            // Запрос считаем ЗДЕСЬ — вызов настоящий: busy-проверка пройдена, показ ещё
            // не начат. Раньше «запрос» уходил до этой проверки, поэтому запросов в статистике
            // было заметно больше, чем показов.
            if (placement == InterstitialPlacement)   CrossPromoAnalytics.ReportInterRequested(placement);
            else if (placement == RewardedPlacement)  CrossPromoAnalytics.ReportRewardRequested(placement);

#if AMZN_IAP_ENABLED
            // Награда выдаётся один раз за показ: концом ролика или покупкой мини-игры из него.
            _pendingReward = null;
            if (onRewarded != null)
            {
                Action reward = onRewarded;
                bool rewarded = false;
                onRewarded = () =>
                {
                    if (rewarded) return;
                    rewarded = true;
                    reward.Invoke();
                };
                _pendingReward = onRewarded;
            }

            Action close = onClose;
            Action pendingReward = _pendingReward;
            onClose = () =>
            {
                // Закрылся именно этот показ: его награда и его клик больше не ждут покупки.
                if (_pendingReward == pendingReward) _pendingReward = null;
                IapHub?.OnVideoClosed();
                close?.Invoke();
            };
#endif

            if (!ignoreShowLimit) _crossPromoConfig?.CheckVideosShowLimit();
            _crossPromoConfig?.ApplyCooldownFilter(_lastShownConfig?.Title ?? _lastShownTitleFromPrefs, ignoreShowLimit);

            if (_crossPromoConfig?.Videos == null || _crossPromoConfig.Videos.Count == 0)
            {
                Debug.LogWarning("[CrossPromoModule] No video promos available in config.");
                CrossPromoAnalytics.ReportDisplayFailed(placement, "no_fill", null, null);
                // Показывать нечего — возможно, конфиг просто не доехал на старте. Заводим
                // фоновую дозагрузку, чтобы сессия не осталась без рекламы навсегда.
                EnsureConfigRetryRunning("no_fill");
                onClose?.Invoke();
                yield break;
            }

            Debug.Log($"[CrossPromoModule] Show: forcedConfig='{forcedConfig?.Title}', _preloadedConfig='{_preloadedConfig?.Title}', _lastShownConfig='{_lastShownConfig?.Title}'");
            // В старой схеме прелоаженный креатив ищем в актуальном списке по Title:
            // ApplyCooldownFilter каждый показ пересобирает Videos свежими Copy()-объектами,
            // поэтому ссылка, сохранённая при прелоаде, в текущем списке отсутствует ВСЕГДА.
            // Заодно берём актуальный объект, а не сохранённый снимок. В позиционной схеме
            // Peek проверяет токен по исходному индексу JSON и текущей доступности креатива.
            PromoConfiguration config = forcedConfig;
            Action onShown = null;
            var rotation = _crossPromoConfig.PositionRotation;
            if (config == null && rotation.IsOrdered)
            {
                var selection = rotation.Peek(_crossPromoConfig.Videos,
                    _lastShownConfig?.Title ?? _lastShownTitleFromPrefs,
                    pool => SelectWeightedRandom(pool, _lastShownConfig), ignoreShowLimit);
                config = selection?.Video;
                // Захватываем именно выбранный токен: прелоад и неудавшийся показ не двигают курсор.
                onShown = () => rotation.Commit(selection);
            }
            else if (config == null && _preloadedConfig != null)
                config = _crossPromoConfig.Videos.Find(v => v.Title == _preloadedConfig.Title);

            // Прелоад потреблён — либо отброшен, если креатив успел выпасть из пула (юзер
            // поставил рекламируемый пейд / кулдаун / лимит показов). Чистим в обоих случаях:
            // иначе следующий показ повторил бы тот же ролик в обход кулдауна, а докачка
            // следующего креатива не запустилась бы из-за дедупа.
            _preloadedConfig = null;

            if (config == null && !rotation.IsOrdered)
                config = SelectWeightedRandom(_crossPromoConfig.Videos, _lastShownConfig);

            Debug.Log($"[CrossPromoModule] Show: selected config='{config?.Title}'");

            if (config == null || (string.IsNullOrWhiteSpace(config.VideoUrl) && string.IsNullOrWhiteSpace(config.FileName)))
            {
                Debug.LogWarning("[CrossPromoModule] Selected video promo has no URL or file name.");
                CrossPromoAnalytics.ReportDisplayFailed(placement, "no_url", null, config != null ? BuildBannerData(config) : null);
                onClose?.Invoke();
                yield break;
            }

            // ExoPlayer backend renders through a native StyledPlayerView overlay (no Unity
            // RawImage / preload-swap pipeline). Analytics/tracking/redirect/cooldown stay on
            // the C# bridge; we only hand it the selected config and the callbacks.
            if (_videoBackend == VideoPlayerBackend.ExoPlayer)
            {
                _lastShownConfig = config;

                // «Показ» (inter/reward_displayed + cp_impression + Adjust-impression + счётчик
                // показов) теперь репортит сам оверлей — на первом отрисованном кадре, а не здесь,
                // ещё до фактического показа. Если видео не загрузится, показ не засчитается, а
                // уйдёт crosspromo_*_display_failed.
                EnsureExoOverlay();
                _exoOverlay.Show(
                    config,
                    placement,
                    onClose: () => onClose?.Invoke(),
                    onCTA: onCTAClick,
                    onCompleted: onRewarded,
                    onShown: onShown,
                    closeDelaySeconds: _crossPromoConfig.CloseDelaySeconds);
                yield break;
            }

            if (_videoOverlay == null)
            {
                Debug.LogError("[CrossPromoModule] VideoOverlay is not assigned. Cannot show video promo.");
                onClose?.Invoke();
                yield break;
            }

            bool usedPreload = false;
            if (_preloadPlayer != null)
            {
                string preloadUrl = ResolvePromoUrl(config);
                if (_preloadPlayer.PreloadedUrl == preloadUrl && _preloadPlayer.IsLoading)
                {
                    Debug.Log("[CrossPromoModule] Preload still loading, waiting...");
                    while (_preloadPlayer != null && _preloadPlayer.IsLoading)
                        yield return null;
                }

                if (_preloadPlayer != null
                    && _preloadPlayer.IsPreloaded
                    && _preloadPlayer.PreloadedUrl == preloadUrl)
                {
                    _preloadPlayer.OnError -= HandlePreloadError;
                    _preloadPlayer.Loop = false;
                    _videoOverlay.SwapVideoPlayer(_preloadPlayer);
                    _preloadPlayer = null;
                    _preloadedConfig = null;
                    usedPreload = true;
                }
            }

            if (!usedPreload && _videoOverlay.VideoPlayer != null)
                _videoOverlay.VideoPlayer.SetBackend(_videoBackend);

            _lastShownConfig = config;

            if (placement == InterstitialPlacement)
            {
                var data = BuildBannerData(config);
                CrossPromoAnalytics.ReportInterDisplayed(data, placement);
            }
            else if (placement == RewardedPlacement)
            {
                var data = BuildBannerData(config);
                CrossPromoAnalytics.ReportRewardDisplayed(data, placement);
            }

            Action rewardHandler = null;
            if (onRewarded != null)
            {
                rewardHandler = () =>
                {
                    _videoOverlay.OnVideoCompleted -= rewardHandler;
                    onRewarded.Invoke();
                };
                _videoOverlay.OnVideoCompleted += rewardHandler;
            }

            _videoOverlay.Show(config, placement, () =>
            {
                // Closed before the end (early close button): drop the pending reward so it
                // is not granted by the next video that plays to the end.
                if (rewardHandler != null && _videoOverlay != null)
                    _videoOverlay.OnVideoCompleted -= rewardHandler;
                onClose?.Invoke();
            }, onCTAClick, onShown, _crossPromoConfig.CloseDelaySeconds);

            StartCoroutine(DeferredPreloadNextVideo());
        }

        private IEnumerator DeferredPreloadNextVideo()
        {
            // Wait until the current video has finished and its MediaCodec has been
            // fully released. Preloading while the current MediaCodec is still alive
            // competes for hardware decoders on Android (MTK MT8169 / Amazon Fire
            // deadlocks the Unity main thread — see Log MGH 2805 freeze).
            float waitStart = Time.realtimeSinceStartup;
            const float maxWait = 120f;

            while (Time.realtimeSinceStartup - waitStart < maxWait)
            {
                if (_videoOverlay == null || !_videoOverlay.IsVisible)
                    break;

                var p = _videoOverlay.VideoPlayer;
                // ВАЖНО: Completed НЕ выпускает — на этом состоянии Stop() ещё не
                // успел сработать (либо вообще не позван), MediaCodec жив.
                // Idle/Error = декодер уже точно отпущен Stop()'ом или ошибкой.
                if (p == null
                    || p.State == CrossPromoVideoPlayer.PlaybackState.Idle
                    || p.State == CrossPromoVideoPlayer.PlaybackState.Error)
                    break;

                yield return null;
            }

            // Грейс с 0.15с до 1.5с: даём native MediaCodec.release() добежать.
            // MTK OMX teardown (~5 потоков: ColorConvert/Decode/Poll/MDP) тянется
            // 300–800мс, plus IPC до mediaserver. С 0.15с ловили race: новый
            // Prepare стартовал, пока старый decoder ещё держал handle.
            yield return new WaitForSecondsRealtime(1.5f);

            Debug.Log($"[CrossPromoModule][T={Time.realtimeSinceStartup:F2}] Deferred preload trigger (waited {Time.realtimeSinceStartup - waitStart:F2}s)");
            PreloadNextVideo();
        }

        private static BannerData BuildBannerData(PromoConfiguration config)
        {
            return new BannerData(
                config.Title, null, config.RedirectUrl, config.TrackingUrl,
                config.AppPackageName?.Count > 0 ? config.AppPackageName[0] : null);
        }

        private void EnsureExoOverlay()
        {
            if (_exoOverlay != null) return;

            // The GameObject name is the UnitySendMessage target for the native overlay's
            // callbacks, so it must stay unique and alive across scene loads.
            var go = new GameObject("CrossPromoExoOverlayBridge");
            _exoOverlay = go.AddComponent<CrossPromoExoNativeOverlay>();
            DontDestroyOnLoad(go);
        }

        private CrossPromoVideoPlayer EnsurePreloadPlayer()
        {
            if (_preloadPlayer != null) return _preloadPlayer;

            // Preloader lives on a detached DontDestroyOnLoad GameObject so that:
            //  * deactivation of the CrossPromo module's host GO doesn't silently cancel
            //    Unity VideoPlayer.Prepare() (which happens on inactive hierarchy);
            //  * scene changes don't wipe the buffered video.
            // It has no RawImage / MeshRenderer target, so its RenderTexture is never
            // displayed and audio stays silent (we only Prepare, not Play, until swap).
            //
            // Create inactive first so Awake() is deferred — lets us set the backend
            // BEFORE Awake() spins up a default Unity VideoPlayer component that
            // would be useless for the ExoPlayer backend.
            var go = new GameObject("CrossPromoPreloader");
            go.SetActive(false);
            _preloadPlayer = go.AddComponent<CrossPromoVideoPlayer>();
            _preloadPlayer.SetBackend(_videoBackend);
            _preloadPlayer.OnError += HandlePreloadError;
            go.SetActive(true);
            DontDestroyOnLoad(go);
            return _preloadPlayer;
        }

        /// <summary>
        /// Готовит следующий креатив к показу. Для ExoPlayer-бэкенда это фоновая докачка
        /// ролика в дисковый кэш ExoPlayer (нативный <c>CrossPromoExoCache</c>), для
        /// Unity-бэкенда — прогрев выделенного <see cref="CrossPromoVideoPlayer"/>.
        /// Вызывается на старте (после загрузки конфига) и на каждом конце показа —
        /// см. <see cref="CrossPromoExoNativeOverlay"/>.
        /// </summary>
        internal void PreloadNextVideo()
        {
            if (!Enabled || !SdkMonetization.IsEnabled) return;

            if (_crossPromoConfig == null)
                return;

            // Дедуп только для Exo: нативная докачка уходит в фон и о своём завершении не
            // сообщает, поэтому единственный признак «уже готов / уже качается» —
            // непустой _preloadedConfig. Unity-путь опирается на состояние _preloadPlayer и
            // обязан уметь перезапускаться (RefreshPreloadIfStale) — его guard не касается.
            if (_videoBackend == VideoPlayerBackend.ExoPlayer && _preloadedConfig != null)
                return;

            // После исчерпания обычного пула заранее готовим JSON-фолбэк. HasFill по-прежнему
            // учитывает cap, поэтому готовый MAX сохраняет приоритет на следующем запросе.
            bool ignoreShowLimit = !_crossPromoConfig.HasAvailableVideos();
            if (!ignoreShowLimit) _crossPromoConfig.CheckVideosShowLimit();
            _crossPromoConfig.ApplyCooldownFilter(_lastShownConfig?.Title ?? _lastShownTitleFromPrefs, ignoreShowLimit);
            if (_crossPromoConfig.Videos == null || _crossPromoConfig.Videos.Count == 0)
                return;

            Debug.Log($"[CrossPromoModule] PreloadNextVideo: _lastShownConfig='{_lastShownConfig?.Title}', videos.Count={_crossPromoConfig.Videos.Count}");
            var rotation = _crossPromoConfig.PositionRotation;
            var next = rotation.IsOrdered
                ? rotation.Peek(_crossPromoConfig.Videos,
                    _lastShownConfig?.Title ?? _lastShownTitleFromPrefs,
                    pool => SelectWeightedRandom(pool, _lastShownConfig), ignoreShowLimit)?.Video
                : SelectWeightedRandom(_crossPromoConfig.Videos, _lastShownConfig);
            if (next == null || (string.IsNullOrWhiteSpace(next.VideoUrl) && string.IsNullOrWhiteSpace(next.FileName)))
                return;

            // Резолвим URL ДО того, как занять _preloadedConfig: иначе креатив с пустой
            // ссылкой навсегда залипал бы в дедупе и глушил всю дальнейшую докачку.
            string url = ResolvePromoUrl(next);
            if (string.IsNullOrWhiteSpace(url))
                return;

            _preloadedConfig = next;

            if (_videoBackend == VideoPlayerBackend.ExoPlayer)
            {
                LastPreloadRequestedRealtime = Time.realtimeSinceStartup;
                NativePreload(url, next.Title);
                return;
            }

            var player = EnsurePreloadPlayer();
            player.SetBackend(_videoBackend);
            player.Loop = false;
            // Warmup'им КАЖДОЕ предзагружаемое видео, не только первое. Изначально SDK
            // прогревал MediaCodec только на первом preload (через _firstWarmupTriggered),
            // но на практике на слабых Android-устройствах следующие preload'ы стартуют
            // с холодным декодером — отсюда 5-7 секунд лага при показе. Лишний muted-loop
            // в фоне на одном дополнительном MediaCodec — приемлемая цена, чтобы каждый
            // последующий swap был мгновенным.
            player.WarmupOnReady = true;
            _firstWarmupTriggered = true;
            player.Preload(url);
            Debug.Log($"[CrossPromoModule] Preloading next video on dedicated player: {next.Title} (warmup={player.WarmupOnReady})");

            // Запрос («requested») больше НЕ шлётся из preload: preload — это внутренняя
            // подготовка, а не запрос показа. Событие уходит из ShowVideoInternalCoroutine,
            // когда пользователь реально запрашивает показ.
        }

        /// <summary>
        /// Фоновая докачка ролика в дисковый кэш нативного ExoPlayer. Fire-and-forget:
        /// нативная сторона качает на своём потоке и о результате не сообщает. Любой сбой
        /// здесь безвреден — показ просто отработает как раньше, стримом.
        /// </summary>
        private static void NativePreload(string url, string title)
        {
            // streamingAssets / локальный файл кэшировать незачем — он и так на устройстве.
            if (!CrossPromoAdjustTracking.IsHttpUrl(url))
                return;

            // Платформенный guard обязателен: PreloadNextVideo зовётся из Initialize, где
            // try/finally без catch — в Editor непойманный AndroidJavaException оборвал бы
            // инициализацию модуля целиком.
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                ExoCacheClass?.CallStatic("preload", url);
                Debug.Log($"[CrossPromoModule] Native preload requested: '{title}'");
            }
            catch (System.Exception e)
            {
                Debug.LogWarning($"[CrossPromoModule] Native preload call failed: {e.Message}");
            }
#endif
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        private static AndroidJavaClass _exoCacheClass;

        /// <summary>
        /// Ленивая ссылка на нативный класс кэша, живущая весь процесс. Пересоздавать
        /// AndroidJavaClass на каждое обращение нельзя: <see cref="IsPreloadedVideoCached"/>
        /// опрашивают из Update.
        /// </summary>
        private static AndroidJavaClass ExoCacheClass
        {
            get
            {
                if (_exoCacheClass != null) return _exoCacheClass;
                try
                {
                    _exoCacheClass = new AndroidJavaClass("com.amzngod.exoplayer.CrossPromoExoCache");
                }
                catch (System.Exception e)
                {
                    Debug.LogWarning($"[CrossPromoModule] CrossPromoExoCache is unavailable: {e.Message}");
                }
                return _exoCacheClass;
            }
        }
#endif

        /// <summary>
        /// True, когда следующий креатив реально лежит в дисковом кэше и стартует без
        /// буферизации.
        /// <para>
        /// В отличие от <see cref="IsVideoReady"/> (который для ExoPlayer-бэкенда лишь
        /// сообщает, что конфиг не пуст) это честный признак готовности. Именно поэтому он
        /// НЕ годится как условие показа рекламы: если кэш на устройстве недоступен или
        /// докачка не прошла, он останется false навсегда — и показы прекратились бы совсем.
        /// Предназначен для отладочных и тестовых сборок.
        /// </para>
        /// </summary>
        /// <summary>
        /// <see cref="Time.realtimeSinceStartup"/> на момент, когда докачка следующего креатива
        /// была ЗАПРОШЕНА, либо -1, если в этой сессии её ещё не запрашивали.
        /// <para>
        /// Нужен, чтобы измерить именно длительность докачки. Считать её от момента, когда
        /// предыдущий креатив был потреблён показом, нельзя: докачка стартует не тогда, а на
        /// конце ролика (OnExoOverlayCompleted), поэтому в такой интервал попадает всё
        /// проигрывание рекламы — и «2 секунды качалось» превращается в «18 секунд».
        /// </para>
        /// </summary>
        public float LastPreloadRequestedRealtime { get; private set; } = -1f;

        public bool IsPreloadedVideoCached
        {
            get
            {
#if !UNITY_ANDROID || UNITY_EDITOR
                // Нативного кэша здесь нет — не блокируем отладку в Editor.
                return IsVideoReady;
#else
                if (_videoBackend != VideoPlayerBackend.ExoPlayer)
                    return IsVideoReady;   // Unity-бэкенд: готовность = прогретый preload-плеер

                if (_preloadedConfig == null)
                    return false;          // докачка ещё не выбрала креатив либо уже потреблена

                try
                {
                    string url = ResolvePromoUrl(_preloadedConfig);
                    if (string.IsNullOrWhiteSpace(url))
                        return false;

                    // Локальный креатив кэшировать нечего — он и так на устройстве.
                    if (!CrossPromoAdjustTracking.IsHttpUrl(url))
                        return true;

                    return ExoCacheClass != null && ExoCacheClass.CallStatic<bool>("isCached", url);
                }
                catch (System.Exception e)
                {
                    Debug.LogWarning($"[CrossPromoModule] isCached call failed: {e.Message}");
                    return false;
                }
#endif
            }
        }

        // Internal for EditMode tests.
        internal static string ResolvePromoUrl(PromoConfiguration config)
        {
            if (!string.IsNullOrWhiteSpace(config.VideoUrl))
                return config.VideoUrl;

            if (!string.IsNullOrWhiteSpace(config.FileName))
            {
                string ext = config.FileExtension.ToString();
                string fileName = config.FileName.EndsWith($".{ext}", System.StringComparison.OrdinalIgnoreCase)
                    ? config.FileName
                    : $"{config.FileName}.{ext}";
                return System.IO.Path.Combine(Application.streamingAssetsPath, fileName);
            }

            return null;
        }

        // Internal for EditMode tests.
        internal static PromoConfiguration SelectWeightedRandom(List<PromoConfiguration> videos, PromoConfiguration exclude = null)
        {
            if (videos == null || videos.Count == 0)
                return null;

            // Title-based exclude comparison: reference equality breaks if the Videos
            // list was rebuilt (e.g. config reparse), producing a silently biased pool.
            var pool = (exclude != null && videos.Count > 1)
                ? videos.Where(v => v.Title != exclude.Title).ToList()
                : videos;

            if (pool.Count == 0)
                pool = videos;

            float total = pool.Sum(v => v.Weight);
            Debug.Log($"[CrossPromoModule] SelectWeightedRandom: pool={pool.Count}/{videos.Count}, excludeTitle='{exclude?.Title}', total={total:F4}, weights=[{string.Join(",", pool.Select(v => $"{v.Title}:{v.Weight:F3}"))}]");

            if (total <= 0)
            {
                Debug.LogWarning($"[CrossPromoModule] SelectWeightedRandom: total weight <= 0, falling back to pool[0]='{pool[0].Title}'");
                return pool[0];
            }

            float random = UnityEngine.Random.Range(0f, total);
            float cumulative = 0f;

            foreach (var video in pool)
            {
                cumulative += video.Weight;
                if (random < cumulative)
                {
                    Debug.Log($"[CrossPromoModule] SelectWeightedRandom: random={random:F4} → picked '{video.Title}'");
                    return video;
                }
            }

            Debug.Log($"[CrossPromoModule] SelectWeightedRandom: random={random:F4} → fallthrough, picked '{pool[pool.Count - 1].Title}'");
            return pool[pool.Count - 1];
        }

        #endregion

        public override void Cleanup()
        {
        }
    }
}
#endif
