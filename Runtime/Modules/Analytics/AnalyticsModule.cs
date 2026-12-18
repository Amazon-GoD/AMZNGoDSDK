#if AMZN_ANALYTICS_ENABLED
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

namespace AMZNGoDSDK.Runtime
{
    // Единственный владелец HTTP-канала /v1/events: first_open (paid/free) на инициализации,
    // cp_impression / cp_click из CrossPromoModule через делегаты в AmznGoDSDKCore,
    // mediation_impression / mediation_click из AppLovinAnalytics (показы медиации: у них нет
    // paid_app_id, поэтому схема своя),
    // iap_link из InAppPurchaseModule (связка device ↔ Amazon-покупатель, по завершении
    // полной сверки GetPurchaseUpdates) и attribution (источник трафика из Adjust).
    // Идемпотентность first_open и кэш device_id_hash через PlayerPrefs с историческими
    // ключами cp_* — это намеренно: апгрейд не должен повторять first_open.
    // Сохранённый device_id используется только после проверки текущего Fire ID.
    // С 1.0.9 баннерные показы (CP-баннер и MAX-баннер) не уходят по одному: они копятся в
    // BannerImpressionBatcher и отправляются одним событием с полем "n" не чаще раза в 5 минут на
    // ключ; до окна пачка закрывается только на смене суток UTC, при n = 1000 и на выходе.
    // Каждое событие несёт sdk_version и app_version.
    // С 1.0.10 first_open дополнительно «заявляет» игру для BI: console_id, adjust_app_token,
    // is_debug, installer (см. FirstOpenClaim). Остальные события не меняются.
    // С 1.0.11 first_open несёт профиль игры (см. GameProfile): ключи Firebase, AppMetrica и
    // AppLovin, которые лежат в сборке. Читается один раз за процесс и только когда first_open
    // действительно уходит.
    // С 1.1.0 каждое событие несёт ab_group, пока группа теста задана (SetAbGroup), а канал
    // получил события мини-игр за IAP: cp_iap_purchase_start / cp_iap_purchase_result,
    // cp_hub_open, cp_minigame_enter / cp_minigame_exit и поля контекста у cp_impression /
    // cp_click. Покупка и клик, который её начал, — критичные события: очередь их не вытесняет,
    // часы устройства их не отменяют, а повтор идёт раз в минуту (см. AnalyticsEventQueue).
    // An install without a Fire ID (an Amazon Kids child profile first of all) used to be visible
    // only as device_id_hash "unattributed", the same for every such device. Its events now also
    // carry install_id and, when the system reported the all-zero ID, child_profile
    // (see ApplyIdentityContext). Events from a device with a Fire ID do not change.
    public class AnalyticsModule : ModuleBase
    {
        private const long MinTimestampMs = 1577836800000L;
        private const int DeviceIdMaxAttempts = 10;
        private const float DeviceIdRetryInterval = 2f;
        private const string Tag = "[Analytics]";

        // Потолок HTTP-запроса. Без него зависший сокет висит вечно и держит корутину.
        private const int HttpTimeoutSeconds = 15;

        // Сколько ждём резолва device_id перед отправкой события, попавшего в первые
        // мгновения после старта (до того как пришёл колбэк Fire ID). Обычно резолв
        // происходит за десятки миллисекунд, поэтому клик по CTA этим не тормозится.
        private const float DeviceIdWaitForEventSeconds = 6f;

        // Значение device_id_hash для устройств без Fire ID. Пустая строка на бэкенде
        // неотличима от потерянного поля, поэтому отсутствие идентификатора кодируется явно.
        private const string UnattributedDeviceId = "unattributed";

        // Идемпотентность iap_link: SHA-256 от device_id + amazon_user_id + отсортированного списка
        // receipt_ids последней ДОСТАВЛЕННОЙ связки. Пишется только по HTTP 2xx — тот же
        // принцип, что у флага first_open: Rejected/транзиент не должны хоронить связку.
        private const string IapLinkHashKey = "amzn_iap_link_hash";

        // Идемпотентность attribution: последняя ДОСТАВЛЕННАЯ пара Fire ID / TrackerToken.
        // Сброс Fire ID или реатрибуция требуют новой связки.
        private const string AttributionTokenKey = "amzn_attribution_tracker_token";

        // Атрибуция Adjust резолвится асинхронно, иногда спустя десятки секунд после
        // установки. Не успела за эти попытки — доберём на OnApplicationFocus и на
        // следующем запуске (Adjust кэширует атрибуцию нативно).
        private const int AttributionMaxAttempts = 15;
        private const float AttributionRetryIntervalSeconds = 2f;

        // Баннерные показы склеиваются (см. BannerImpressionBatcher). Буфер незакрытых пачек
        // лежит на диске так же, как очередь: показы переживают паузу, убийство процесса и
        // падение. Проверка окна — по таймеру, потому что скрытый баннер новых показов не даёт.
        private const string BannerPlacement = "banner";
        private const string BannerBatchesKey = "amzn_banner_impression_batches";
        private const float BannerBatchCheckIntervalSeconds = 5f;

        // Повтор недоставленного баннерного события внутри сессии. Пока оно в очереди, пачки по
        // окну не закрываются, а FlushQueue сама зовётся только на старте, паузе и фокусе. Минута,
        // а не тик таймера: среди транзиентных ошибок есть 429, его нельзя долбить каждые 5 секунд.
        private const float BannerQueueRetryIntervalSeconds = 60f;

        // Неизвестная выручка показа в протоколе — -1, как её отдаёт MAX.
        private const double UnknownRevenue = -1d;

        // Креатив или кнопка хаба продаёт мини-игру внутри игры (CrossPromoEventContext.Mode).
        private const string IapMode = "iap";

        // Режим Appstore SDK, когда IAP-модуль его не узнал.
        private const string UnknownAppstoreSdkMode = "unknown";

        // Группа теста. Статическое поле, потому что билдеры событий статические, а конфиг
        // кросс-промо этой сборке не виден: группу задаёт снаружи тот, кто её знает.
        private static string s_abGroup;

        // What the events of a session without a Fire ID say about it. Static because the event
        // builders are static. Both stay empty on a device with a Fire ID.
        private static bool s_childProfile;
        private static string s_installId;

        private string _baseUrl;
        private string _apiKey;
        private string _appType;
        private string _defaultPromotedAppId;
        private string _consoleId;
        private string _adjustAppToken;
        private Func<GameProfile.Values> _gameProfileProvider;
        private GameProfile.Values _gameProfile;
        private bool _gameProfileCollected;
        private string _deviceIdHash;
        private bool _deviceIdResolved;
        private bool _flushing;
        private bool _firstOpenInFlight;
        private bool _attributionRoutineRunning;
        private bool _identityRefreshRunning;
        private bool _runtimeStarted;
        private bool _resumeAfterActivation;
        private readonly HashSet<string> _preparingEventBodies = new HashSet<string>(StringComparer.Ordinal);

        // Незакрытые пачки баннерных показов. Не транзиентное состояние: ResetTransientState их
        // не трогает, а с диска они читаются один раз за процесс.
        private readonly BannerImpressionBatcher _bannerBatches = new BannerImpressionBatcher();
        private bool _bannerBatchesLoaded;
        private bool _bannerBudgetFullLogged;

        // Пачки, отправленные таймером и ещё ждущие ответа. Они уже в очереди, и повтор очереди
        // в это время отправил бы их второй раз.
        private int _bannerSendsInFlight;

        // То же для критичных событий: первая отправка ещё в полёте — минутный повтор очереди ждёт.
        private int _criticalSendsInFlight;

        // Связка, отправка которой уже в полёте: сверка IAP может завершиться несколько
        // раз подряд (init + после покупки), и без этой защёлки одна и та же связка ушла
        // бы параллельно дважды до того, как первая доставка запишет хеш в PlayerPrefs.
        private string _iapLinkInFlightHash;

#if AMZN_ADJUST_ENABLED
        private AdjustSdk.AdjustAttribution _pendingAttribution;
#endif

        private static string AppId => Application.identifier;

        private static string AppVersion => Application.version;

        // Отсутствующий Fire ID — легальное состояние: фолбэков на adid / android_id больше нет.
        // Готовность определяется фактом резолва, а не непустым хэшем, иначе такие устройства
        // молча перестали бы слать события; в payload вместо хэша уходит UnattributedDeviceId.
        public bool IsReady => Initialized && _deviceIdResolved;

        private string EventDeviceIdHash =>
            string.IsNullOrEmpty(_deviceIdHash) ? UnattributedDeviceId : _deviceIdHash;

        /// <summary>
        /// Задаёт группу теста. Пока она задана, каждое новое событие несёт <c>ab_group</c>;
        /// null или пустая строка — группы нет, поле не пишется. Событие, уже лежащее в очереди,
        /// уходит с группой момента своего создания.
        /// </summary>
        public static void SetAbGroup(string groupOrNull) =>
            s_abGroup = string.IsNullOrEmpty(groupOrNull) ? null : groupOrNull;

        /// <summary>Текущая группа теста или null.</summary>
        public static string AbGroup => s_abGroup;

        // Идентичность для баннерной пачки: null, пока device_id не резолвился, — такая пачка
        // привяжется к первому резолву (BannerImpressionBatcher.BindIdentity) и до него не уйдёт.
        private string BannerBatchIdentity => _deviceIdResolved ? EventDeviceIdHash : null;

        /// <summary>
        /// Sets the <c>child_profile</c> and <c>install_id</c> fields of every event built from now
        /// on. An event already in the queue keeps the fields it was built with. An install ID that
        /// is not 32 lowercase hex characters is not sent.
        /// </summary>
        // Internal for EditMode tests.
        internal static void SetIdentityContext(bool childProfile, string installId)
        {
            s_childProfile = childProfile;
            s_installId = DeviceIdProvider.IsValidInstallId(installId) ? installId : null;
        }

        /// <param name="consoleId">Console ID из настроек Analytics; пусто — поле console_id не отправляется.</param>
        /// <param name="adjustAppToken">Ключ Adjust, если модуль Adjust включён, иначе null.</param>
        /// <param name="gameProfile">Провайдер профиля игры для first_open (с 1.0.11); null — first_open без профиля.
        /// Вызывается не здесь, а при первой отправке first_open.</param>
        public void Construct(bool enable, string baseUrl, string apiKey, AnalyticsAppType appType, string defaultPromotedAppId,
            string consoleId = null, string adjustAppToken = null, Func<GameProfile.Values> gameProfile = null)
        {
            Enabled = enable;
            _baseUrl = baseUrl?.TrimEnd('/');
            _apiKey = apiKey;
            _appType = appType == AnalyticsAppType.Paid ? "paid" : "free";
            _defaultPromotedAppId = defaultPromotedAppId;
            _consoleId = consoleId;
            _adjustAppToken = adjustAppToken;
            _gameProfileProvider = gameProfile;
            _gameProfile = null;
            _gameProfileCollected = false;

            // В билд None попасть не может — его отсекает AnalyticsAppTypeBuildGuard. Остаётся
            // Play mode после старта редактора, когда тип ещё сброшен: слать события с
            // додуманным free/paid нельзя, они навсегда испортят разбивку на бэкенде.
            if (Enabled && appType == AnalyticsAppType.None)
            {
                Enabled = false;
                Debug.LogError($"{Tag} App Type не выбран — аналитика отключена для этого запуска. " +
                               "Выставь App Type в AMZN GoD/SDK Settings → Analytics.");
                return;
            }

            if (Enabled && string.IsNullOrWhiteSpace(_baseUrl))
                Debug.LogWarning($"{Tag} Construct: baseUrl is empty — events will not be sent");
            if (Enabled && string.IsNullOrWhiteSpace(_apiKey))
                Debug.LogWarning($"{Tag} Construct: apiKey is empty — events will not be sent");
            // Один раз на старте: события покупки мини-игр при пустом конфиге не выбрасываются,
            // а копятся в очереди (см. SendEvent) и уйдут только после исправления настроек.
            if (Enabled && (string.IsNullOrWhiteSpace(_baseUrl) || string.IsNullOrWhiteSpace(_apiKey)))
                Debug.LogError($"{Tag} baseUrl or apiKey is empty — mini-game purchase events (cp_iap_purchase_*, cp_click in iap mode) " +
                               "stay in the queue and are NOT delivered until the backend is configured");
            // В сборку такой ID не пропустит ConsoleIdBuildGuard; остаётся Play mode с правленым конфигом.
            if (Enabled && !string.IsNullOrEmpty(_consoleId) && !ConsoleId.IsValid(_consoleId))
                Debug.LogWarning($"{Tag} Console ID '{_consoleId}' is not in the {ConsoleId.Example} format — first_open will be sent without console_id");

            Debug.Log($"{Tag} Constructed — enabled={Enabled}, baseUrl={_baseUrl}, appId={AppId}, appType={_appType}, consoleId={_consoleId}, defaultPromotedAppId={_defaultPromotedAppId}");
        }

        public override void Initialize()
        {
            StopAllCoroutines();
            ResetTransientState();
            _runtimeStarted = true;
            _resumeAfterActivation = false;
            DeviceIdProvider.BeginSession();
            EnsureBannerBatchesLoaded();
            StartCoroutine(InitializeRoutine());
            StartCoroutine(BannerBatchRoutine());
        }

        public override void Cleanup()
        {
            _runtimeStarted = false;
            _resumeAfterActivation = false;
            StopAllCoroutines();
            ResetTransientState();
        }

        private void OnDisable()
        {
            // Component.enabled=false leaves coroutines running; SetActive(false)
            // stops them. Do not depend on iterator finally blocks for stopped work.
            if (gameObject.activeInHierarchy || !_runtimeStarted)
                return;
            StopAllCoroutines();
            ResetTransientState();
            _resumeAfterActivation = true;
        }

        private void OnEnable()
        {
            if (_resumeAfterActivation && Enabled)
                Initialize();
        }

        private void ResetTransientState()
        {
            // Disk-backed events survive; transient preparation/in-flight markers do not.
            _preparingEventBodies.Clear();
            _flushing = false;
            _firstOpenInFlight = false;
            _attributionRoutineRunning = false;
            _identityRefreshRunning = false;
            _iapLinkInFlightHash = null;
            _bannerSendsInFlight = 0;
            _criticalSendsInFlight = 0;
            _deviceIdHash = null;
            _deviceIdResolved = false;
            // The identity is unknown again, and so is the reason it may be missing.
            SetIdentityContext(false, null);
        }

        private IEnumerator InitializeRoutine()
        {
            yield return ResolveDeviceId();

            if (string.IsNullOrEmpty(_deviceIdHash))
                Debug.LogWarning($"{Tag} Fire ID unavailable — events will be sent with device_id_hash='{UnattributedDeviceId}', " +
                                 $"child_profile={(s_childProfile ? "true" : "false")}, install_id={(string.IsNullOrEmpty(s_installId) ? "none" : s_installId)}");
            else
                Debug.Log($"{Tag} Device ID resolved: {_deviceIdHash}");

            _firstOpenInFlight = true;
            yield return TrySendFirstOpen();
            _firstOpenInFlight = false;

            // Отдельной корутиной: ожидание атрибуции Adjust (до десятков секунд) не должно
            // задерживать флаш очереди. first_open сознательно НЕ ждёт атрибуции — он уходит
            // рано и надёжно, источник трафика доезжает отдельным событием attribution.
            StartCoroutine(ResolveAndSendAttribution());

            yield return FlushQueue();
        }

        private IEnumerator ResolveDeviceId()
        {
            for (int i = 0; i < DeviceIdMaxAttempts; i++)
            {
                Debug.Log($"{Tag} Resolving device ID, attempt {i + 1}/{DeviceIdMaxAttempts}...");

                // null — колбэк Adjust ещё не пришёл, ждём и пробуем снова.
                // "" — Fire ID подтверждённо недоступен, это финальный ответ: шлём пустой идентификатор.
                _deviceIdHash = DeviceIdProvider.TryResolveAndCache();
                if (_deviceIdHash != null)
                {
                    ApplyIdentityContext();
                    _deviceIdResolved = true;
                    yield break;
                }

                // WaitForSecondsRealtime, а не WaitForSeconds: игра ставит timeScale=0 на
                // интерстишеле, и обычный WaitForSeconds там встал бы навсегда — device_id
                // не резолвился бы НИКОГДА, и все события молча выбрасывались.
                yield return new WaitForSecondsRealtime(DeviceIdRetryInterval);
            }

            // Колбэк так и не пришёл за отведённые попытки — считаем Fire ID недоступным,
            // но события всё равно отправляем, с идентификатором UnattributedDeviceId.
            Debug.LogWarning($"{Tag} No Fire ID after {DeviceIdMaxAttempts} attempts — falling back to device_id_hash='{UnattributedDeviceId}'");
            _deviceIdHash = string.Empty;
            ApplyIdentityContext();
            _deviceIdResolved = true;
        }

        /// <summary>
        /// Runs on every resolve verdict, at startup and on the foreground refresh, before the
        /// verdict is published: an event waiting for the resolve is built with the fields already
        /// set. With a Fire ID both fields are cleared. Without one the install ID is read (and
        /// created on the first such launch) and <c>child_profile</c> follows the system read.
        /// </summary>
        private void ApplyIdentityContext()
        {
            if (!string.IsNullOrEmpty(_deviceIdHash))
            {
                SetIdentityContext(false, null);
                return;
            }

            string installId = null;
            try
            {
                installId = DeviceIdProvider.GetOrCreateInstallId();
            }
            catch (Exception e)
            {
                // A failed PlayerPrefs write must not stop the resolve: the events go without install_id.
                Debug.LogWarning($"{Tag} Install ID is not available ({e.GetType().Name}) — events go without install_id");
            }

            SetIdentityContext(DeviceIdProvider.IsChildProfile, installId);
        }

        private IEnumerator TrySendFirstOpen()
        {
            string eventName = _appType == "free" ? "free_first_open" : "paid_first_open";
            string prefsKey = _appType == "free" ? "cp_free_first_open_sent" : "cp_paid_first_open_sent";

            if (PlayerPrefs.HasKey(prefsKey))
            {
                Debug.Log($"{Tag} {eventName} already sent (PlayerPrefs key '{prefsKey}' exists), skipping");
                yield break;
            }

            long ts = GetTimestampMs();
            if (ts < MinTimestampMs)
            {
                Debug.LogWarning($"{Tag} System clock appears incorrect (ts={ts}), skipping {eventName}");
                yield break;
            }

            string deviceIdHash = EventDeviceIdHash;
            string eventId = NewEventId();

            // Профиль игры — статика сборки (ресурсы, манифест, SDK Settings). Читается здесь, а не
            // в OnAwake: JNI идёт только на установке, а не на каждом запуске, и один раз за процесс.
            // Сбой чтения не мешает first_open: он уходит без профиля.
            if (!_gameProfileCollected)
            {
                _gameProfile = GameProfile.SafeCollect(_gameProfileProvider);
                _gameProfileCollected = true;
            }

            // Заявка собирается на каждой попытке, а не хранится: first_open не лежит в очереди,
            // повтор на фокусе и следующем запуске строит событие заново.
            string claimFields = FirstOpenClaim.BuildJsonFields(_consoleId, _adjustAppToken, Debug.isDebugBuild, GetInstallerName()) +
                                 GameProfile.BuildJsonFields(_gameProfile);
            string json = BuildFirstOpenJson(eventName, AppId, _appType, deviceIdHash, ts, eventId, claimFields);
            Debug.Log($"{Tag} Sending {eventName}: app_id={AppId}, app_type={_appType}, device_id_hash={deviceIdHash}, ts={ts}, event_id={eventId}, profile={GameProfile.DescribePresent(_gameProfile)}");

            var outcome = SendOutcome.Retry;
            yield return SendEvent(json, o => outcome = o);

            switch (outcome)
            {
                case SendOutcome.Delivered:
                    // Флаг ставится ТОЛЬКО на подтверждённую доставку (HTTP 2xx). Раньше сюда
                    // попадал и любой 4xx — при ротации ключа бэкенд отдавал 401, событие
                    // считалось доставленным, и устройство навсегда выпадало из воронки.
                    PlayerPrefs.SetInt(prefsKey, 1);
                    PlayerPrefs.Save();
                    Debug.Log($"{Tag} {eventName} confirmed, saved PlayerPrefs key '{prefsKey}'");
                    break;

                case SendOutcome.Rejected:
                    // Бэкенд отверг событие по существу (400/404/422) — повтор не поможет.
                    // Флаг не ставим: если это окажется дефектом бэкенда, следующий запуск
                    // попробует снова, а не похоронит first_open навсегда.
                    Debug.LogError($"{Tag} {eventName} rejected by backend — not retrying this session, flag NOT set");
                    break;

                default:
                    // Транзиентный сбой. В общую очередь first_open НЕ кладём: он останется там
                    // и уйдёт при флаше, а следующий запуск (флаг-то не выставлен) отправит его
                    // ещё раз — на бэкенде получится дубль. Вместо этого просто пробуем снова
                    // при возврате фокуса и на следующем запуске.
                    Debug.LogWarning($"{Tag} {eventName} failed to send (transient) — will retry on focus / next launch");
                    break;
            }
        }

        public void TrackImpression(string paidAppId) => TrackImpression(paidAppId, null);

        /// <summary>
        /// Показ кросс-промо. Полноэкранный (и без плейсмента) уходит отдельным событием, как
        /// раньше; показ баннера (<c>placement = "banner"</c>) с 1.0.9 копится в пачке и уходит
        /// одним <c>cp_impression</c> с <c>n</c> (см. <see cref="BannerImpressionBatcher"/>).
        /// </summary>
        public void TrackImpression(string paidAppId, string placement) =>
            TrackImpression(paidAppId, placement, default(CrossPromoEventContext));

        /// <summary>
        /// Показ с контекстом (с 1.1.0): <c>mode</c>, <c>creative_title</c>, <c>donor_minigame</c>.
        /// Контекст без <see cref="CrossPromoEventContext.Mode"/> — показ как раньше, без новых
        /// полей. У баннера поля контекста и группа теста сохраняются в пачке и входят в её ключ.
        /// </summary>
        public void TrackImpression(string paidAppId, string placement, CrossPromoEventContext context)
        {
            // ts фиксируем СРАЗУ, в момент показа: если device_id ещё резолвится, отправка
            // подождёт его пару кадров, но время события останется настоящим, а не поздним.
            long ts = GetTimestampMs();
            if (ts < MinTimestampMs)
                return;

            if (IsBannerPlacement(placement))
            {
                AddBannerImpression(paidAppId, ts, context);
                return;
            }

            StartCoroutine(TrackCrossPromoEvent("cp_impression", paidAppId, ts, placement, context, false));
        }

        public void TrackClick(string paidAppId) => TrackClick(paidAppId, null);

        public void TrackClick(string paidAppId, string placement) =>
            TrackClick(paidAppId, placement, default(CrossPromoEventContext));

        /// <summary>
        /// Клик с контекстом (с 1.1.0). Клик в режиме <c>iap</c> — критичное событие: неверные часы
        /// устройства его не отменяют. Перед покупкой мини-игры нужен не этот метод, а
        /// <see cref="EnqueueCrossPromoClick"/>: он сообщает, встал ли клик в очередь.
        /// </summary>
        public void TrackClick(string paidAppId, string placement, CrossPromoEventContext context)
        {
            if (!TryGetClickTimestamp(context, out long ts, out bool clockBad))
                return;
            StartCoroutine(TrackCrossPromoEvent("cp_click", paidAppId, ts, placement, context, clockBad));
        }

        /// <summary>
        /// Awaitable-версия отправки клика — её ждёт оверлей перед открытием стора, чтобы
        /// запрос клика успел уйти до сворачивания приложения.
        /// </summary>
        public IEnumerator TrackClickRoutine(string paidAppId) => TrackClickRoutine(paidAppId, null);

        public IEnumerator TrackClickRoutine(string paidAppId, string placement) =>
            TrackClickRoutine(paidAppId, placement, default(CrossPromoEventContext));

        /// <summary>Awaitable-клик с контекстом (с 1.1.0), см. <see cref="TrackClick(string, string, CrossPromoEventContext)"/>.</summary>
        public IEnumerator TrackClickRoutine(string paidAppId, string placement, CrossPromoEventContext context)
        {
            if (!TryGetClickTimestamp(context, out long ts, out bool clockBad))
                yield break;
            yield return TrackCrossPromoEvent("cp_click", paidAppId, ts, placement, context, clockBad);
        }

        private static bool IsIapMode(CrossPromoEventContext context) =>
            string.Equals(context.Mode, IapMode, StringComparison.Ordinal);

        /// <summary>
        /// Время клика. При часах устройства раньше 2020 обычный клик не отправляется, как и
        /// прежде; клик в режиме <c>iap</c> получает время из <see cref="ResolveCriticalTimestamp(long, long, out bool)"/>.
        /// </summary>
        private static bool TryGetClickTimestamp(CrossPromoEventContext context, out long ts, out bool clockBad)
        {
            ts = GetTimestampMs();
            clockBad = false;
            if (ts >= MinTimestampMs)
                return true;
            if (!IsIapMode(context))
                return false;

            ts = ResolveCriticalTimestamp(ts, 0L, out clockBad);
            return true;
        }

        /// <summary>
        /// Время критичного события. Бэкенд не принимает <c>ts</c> раньше 2020, но событие покупки
        /// выбрасывать нельзя: при таких часах берём доверенное время, если оно есть, иначе время
        /// покупки от Amazon, иначе начало 2020 — и помечаем событие <c>clock_bad</c>.
        /// </summary>
        private static long ResolveCriticalTimestamp(long deviceTsMs, long purchaseDateMs, out bool clockBad)
        {
            long trustedMs = 0L;
            if (deviceTsMs < MinTimestampMs)
            {
                try
                {
                    DateTime? trusted = SdkTrustedTime.UtcNow;
                    if (trusted.HasValue)
                        trustedMs = new DateTimeOffset(DateTime.SpecifyKind(trusted.Value, DateTimeKind.Utc))
                            .ToUnixTimeMilliseconds();
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"{Tag} Trusted time unavailable: {e.Message}");
                }
            }

            return ResolveCriticalTimestamp(deviceTsMs, trustedMs, purchaseDateMs, out clockBad);
        }

        /// <param name="trustedMs">Доверенное время или 0, если его нет.</param>
        // Internal for EditMode tests.
        internal static long ResolveCriticalTimestamp(long deviceTsMs, long trustedMs, long purchaseDateMs, out bool clockBad)
        {
            clockBad = deviceTsMs < MinTimestampMs;
            if (!clockBad)
                return deviceTsMs;
            if (trustedMs >= MinTimestampMs)
                return trustedMs;
            return purchaseDateMs >= MinTimestampMs ? purchaseDateMs : MinTimestampMs;
        }

        /// <summary>
        /// Показ рекламы из медиации AppLovin (событие <c>mediation_impression</c>).
        ///
        /// <para>Отдельный тип события, а не <c>cp_impression</c>: у показа медиации нет
        /// промотируемого приложения, а <c>cp_impression</c> требует <c>paid_app_id</c> и без него
        /// вообще не отправляется. Подстановка <c>DefaultPromotedAppId</c> записала бы в отчёты
        /// кросс-промо показы приложения, которого никто не показывал.</para>
        ///
        /// <para>Зовётся из обработчика <c>OnAdRevenuePaidEvent</c>: MAX присылает его ровно один
        /// раз на показ, и это единственное событие, где есть выручка. Отправка по
        /// <c>OnAdDisplayedEvent</c> дала бы показ без денег и второй запрос ради revenue.</para>
        ///
        /// <para>Interstitial и rewarded — по событию на показ, как раньше. Показы MAX-баннера
        /// (<c>placement = "banner"</c>, каждый автоповтор) с 1.0.9 копятся в пачке: одно событие с
        /// <c>n</c> и суммой выручки этих n показов (см. <see cref="BannerImpressionBatcher"/>).</para>
        /// </summary>
        public void TrackMediationImpression(string network, string adUnit, string placement, double revenue, string precision)
        {
            // ts фиксируем сразу, как в TrackImpression: ожидание резолва device_id не должно
            // сдвигать время события.
            long ts = GetTimestampMs();
            if (ts < MinTimestampMs)
                return;

            if (IsBannerPlacement(placement))
            {
                AddBannerMediationImpression(network, adUnit, revenue, precision, ts);
                return;
            }

            StartCoroutine(TrackMediationEvent("mediation_impression", network, adUnit, placement, revenue, precision, ts));
        }

        /// <summary>
        /// Клик по рекламе из медиации (событие <c>mediation_click</c>). Та же причина отдельного
        /// типа, что и у показа: <c>cp_click</c> завязан на <c>paid_app_id</c>.
        /// <para>
        /// Выручки у клика нет — шлём 0 и пустой precision, чтобы схема события совпадала с
        /// показом и бэкенду не приходилось разбирать два формата.
        /// </para>
        /// </summary>
        public void TrackMediationClick(string network, string adUnit, string placement)
        {
            long ts = GetTimestampMs();
            if (ts < MinTimestampMs)
                return;

            StartCoroutine(TrackMediationEvent("mediation_click", network, adUnit, placement, 0d, null, ts));
        }

        private IEnumerator TrackMediationEvent(
            string eventName, string network, string adUnit, string placement, double revenue, string precision, long ts)
        {
            // Как и в кросс-промо: не теряем событие из первых секунд сессии, ждём резолва
            // device_id ограниченное время вместо раннего выхода.
            // Группа — на момент события, а не после ожидания device_id.
            string abGroup = s_abGroup ?? string.Empty;

            yield return WaitUntilDeviceIdResolved();

            string deviceIdHash = EventDeviceIdHash;
            string eventId = NewEventId();

            string revenueText = revenue.ToString("R", CultureInfo.InvariantCulture);
            Debug.Log($"{Tag} >>> {eventName}: network={network}, ad_unit={adUnit}, placement={placement}, " +
                      $"revenue={revenueText}, app_id={AppId}, " +
                      $"device_id_hash={deviceIdHash}, ts={ts}, event_id={eventId}");

            string json = BuildMediationEventJson(
                eventName, network, adUnit, placement, revenue, precision, AppId, deviceIdHash, ts, eventId, 0, abGroup);

            yield return SendEventWithRetry(json, eventId);
        }

        /// <summary>
        /// paid_app_id события. Мини-игра уходит под своим <c>iap:&lt;id&gt;</c>; подставить ей
        /// платное приложение по умолчанию значило бы смешать её с платными играми в отчётах.
        /// </summary>
        private string ResolvePaidAppId(string paidAppId, CrossPromoEventContext context)
        {
            if (!string.IsNullOrEmpty(paidAppId))
                return paidAppId;
            return IsIapMode(context) ? null : _defaultPromotedAppId;
        }

        private IEnumerator TrackCrossPromoEvent(string eventName, string paidAppId, long ts, string placement,
            CrossPromoEventContext context, bool clockBad)
        {
            string resolvedPaidAppId = ResolvePaidAppId(paidAppId, context);
            if (string.IsNullOrEmpty(resolvedPaidAppId))
            {
                Debug.LogWarning($"{Tag} {eventName} skipped — no paid_app_id (param={paidAppId}, default={_defaultPromotedAppId})");
                yield break;
            }

            string eventId = NewEventId();
            // Группа — на момент события: оба варианта JSON ниже (до и после резолва device_id)
            // обязаны нести одну и ту же.
            string abGroup = s_abGroup ?? string.Empty;
            string pendingJson = null;
            if (eventName == "cp_click")
            {
                // Store navigation may kill the process before the Fire ID arrives.
                // Persist a complete event before the first wait; a restarted process
                // can deliver this same event_id with the original identity snapshot.
                pendingJson = BuildCrossPromoEventJson(eventName, resolvedPaidAppId, AppId,
                    EventDeviceIdHash, ts, eventId, placement, 0, context, abGroup, clockBad);
                if (!AnalyticsEventQueue.TryEnqueue(pendingJson))
                    yield break;
                _preparingEventBodies.Add(pendingJson);
            }

            string json;
            string deviceIdHash;
            try
            {
                yield return WaitUntilDeviceIdResolved();
                deviceIdHash = EventDeviceIdHash;
                json = BuildCrossPromoEventJson(eventName, resolvedPaidAppId, AppId,
                    deviceIdHash, ts, eventId, placement, 0, context, abGroup, clockBad);
                if (pendingJson != null && !AnalyticsEventQueue.ReplaceExact(pendingJson, json))
                    yield break; // An evicted/completed event must not be reinserted.
            }
            finally
            {
                if (pendingJson != null)
                    _preparingEventBodies.Remove(pendingJson);
            }

            Debug.Log($"{Tag} >>> {eventName}: paid_app_id={resolvedPaidAppId}, donor_app_id={AppId}, placement={placement}, device_id_hash={deviceIdHash}, ts={ts}, event_id={eventId}");

            // Без finally: остановленная корутина его не выполнит, счётчик обнуляет ResetTransientState.
            bool critical = pendingJson != null && IsIapMode(context);
            if (critical)
                _criticalSendsInFlight++;
            yield return SendEventWithRetry(json, eventId, enqueue: pendingJson == null);
            if (critical)
                _criticalSendsInFlight--;
        }

        // Internal for EditMode tests.
        internal static bool IsBannerPlacement(string placement) =>
            placement != null && string.Equals(placement.Trim(), BannerPlacement, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Видимый показ CP-баннера (решение «засчитать» принимает CrossPromoBanner, здесь оно не
        /// меняется). Показ только добавляется в пачку; отправляет её BannerBatchRoutine или пауза.
        /// </summary>
        private void AddBannerImpression(string paidAppId, long ts, CrossPromoEventContext context)
        {
            // Выключенная аналитика ничего не копит: таймер пачек живёт только после Initialize.
            if (!Enabled)
                return;

            string resolvedPaidAppId = ResolvePaidAppId(paidAppId, context);
            if (string.IsNullOrEmpty(resolvedPaidAppId))
            {
                Debug.LogWarning($"{Tag} cp_impression skipped — no paid_app_id (param={paidAppId}, default={_defaultPromotedAppId})");
                return;
            }

            // Поля контекста и группа — в пачку: событие строится при её сбросе, иногда в следующей
            // сессии, и текущее состояние к этим показам уже не относится.
            bool hasContext = context.HasValue;
            EnsureBannerBatchesLoaded();
            WarnIfBannerBufferFull(_bannerBatches.AddCrossPromo(BannerBatchIdentity, resolvedPaidAppId, ts,
                hasContext ? context.Mode : null,
                hasContext ? context.CreativeTitle : null,
                hasContext ? context.DonorMiniGame : null,
                s_abGroup));
            SaveBannerBatches();
        }

        /// <summary>Показ MAX-баннера (колбэк выручки): в пачку вместе с выручкой.</summary>
        private void AddBannerMediationImpression(string network, string adUnit, double revenue, string precision, long ts)
        {
            if (!Enabled)
                return;

            EnsureBannerBatchesLoaded();
            WarnIfBannerBufferFull(_bannerBatches.AddMediation(BannerBatchIdentity, network, adUnit, precision, revenue, ts, s_abGroup));
            SaveBannerBatches();
        }

        private static void WarnIfBannerBufferFull(int lostImpressions)
        {
            if (lostImpressions > 0)
                Debug.LogWarning($"{Tag} Pending banner batch buffer full ({BannerImpressionBatcher.MaxPendingBatches} batches), " +
                                 $"dropped the oldest batch ({lostImpressions} impression(s))");
        }

        /// <summary>
        /// Закрывает пачки по окну, в том числе когда баннер уже скрыт и новых показов нет.
        /// WaitForSecondsRealtime — timeScale=0 на интерстишеле не должен останавливать отправку.
        /// Раз в <see cref="BannerQueueRetryIntervalSeconds"/> досылает недоставленное баннерное
        /// событие, иначе после одного транзиентного сбоя окно стояло бы до паузы или фокуса.
        /// На том же тике досылается очередь, пока в ней есть критичное событие (покупка мини-игры).
        /// </summary>
        private IEnumerator BannerBatchRoutine()
        {
            // Один экземпляр на запуск корутины: WaitForSecondsRealtime сбрасывается после
            // каждого ожидания, а новый объект каждые 5 секунд — лишняя аллокация.
            var wait = new WaitForSecondsRealtime(BannerBatchCheckIntervalSeconds);
            // Первый повтор не раньше чем через интервал: InitializeRoutine сам флашит очередь.
            float nextQueueRetryAt = Time.realtimeSinceStartup + BannerQueueRetryIntervalSeconds;

            while (true)
            {
                yield return wait;

                try
                {
                    FlushBannerBatches(BannerBatchFlush.Due, sendNow: true);

                    if (Time.realtimeSinceStartup >= nextQueueRetryAt)
                    {
                        nextQueueRetryAt = Time.realtimeSinceStartup + BannerQueueRetryIntervalSeconds;
                        RetryUndeliveredBannerEvents();
                        RetryUndeliveredCriticalEvents();
                    }
                }
                catch (Exception e)
                {
                    // Исключение не должно навсегда остановить таймер: пачки останутся в буфере.
                    Debug.LogWarning($"{Tag} Banner batch flush failed: {e.Message}");
                }
            }
        }

        /// <summary>
        /// Забирает из буфера пачки (<paramref name="mode"/>), строит по событию на пачку и ставит
        /// их в очередь; при <paramref name="sendNow"/> сразу отправляет, как любое свежее событие.
        ///
        /// <para>Закрывает не больше пачек, чем есть свободных баннерных мест в очереди (10 минус
        /// уже стоящие там баннерные события), самые старые первыми; остальные ждут в буфере на
        /// диске. Иначе очередь молча вытеснила бы стоящие в ней пачки — до 1000 показов каждая.
        /// Пока в очереди есть недоставленное баннерное событие (в полёте или после транзиентной
        /// ошибки), пачки по окну не закрываются: показы копятся дальше, как без сети.</para>
        /// </summary>
        private void FlushBannerBatches(BannerBatchFlush mode, bool sendNow)
        {
            if (!Enabled)
                return;

            EnsureBannerBatchesLoaded();
            if (_bannerBatches.IsEmpty)
                return;

            bool changed = _deviceIdResolved && _bannerBatches.BindIdentity(EventDeviceIdHash);

            // Без сети по окну не закрываем: продолжаем копить в той же пачке.
            if (mode == BannerBatchFlush.Due && !IsInternetAvailable())
                mode = BannerBatchFlush.Required;

            long now = GetTimestampMs();
            List<BannerImpressionBatch> batches = null;
            if (_bannerBatches.CountDue(now, mode) > 0)
            {
                AnalyticsEventQueue.GetBannerBudget(out int queuedBanner, out int freeSlots);

                // Недоставленное баннерное событие в очереди: бэкенд не отвечает или ответ ещё в
                // пути. Закрывать по окну новые пачки незачем — копим в тех же.
                if (mode == BannerBatchFlush.Due && queuedBanner > 0)
                    mode = BannerBatchFlush.Required;

                if (freeSlots > 0)
                {
                    batches = _bannerBatches.TakeDue(now, mode, freeSlots);
                    _bannerBudgetFullLogged = false;
                }
                else if (!_bannerBudgetFullLogged && _bannerBatches.CountDue(now, mode) > 0)
                {
                    _bannerBudgetFullLogged = true;
                    Debug.Log($"{Tag} Banner queue budget full ({queuedBanner} undelivered), {_bannerBatches.Count} batch(es) wait in the pending store");
                }
            }

            if (batches == null || batches.Count == 0)
            {
                if (changed)
                    SaveBannerBatches();
                return;
            }

            var bodies = new List<string>(batches.Count);
            var eventIds = new List<string>(batches.Count);
            foreach (var batch in batches)
            {
                // Новый event_id на каждую пачку: повтор этой же пачки снимается дедупом бэкенда.
                string eventId = NewEventId();
                bodies.Add(BuildBannerBatchJson(batch, eventId));
                eventIds.Add(eventId);
                Debug.Log($"{Tag} >>> {batch.EventName} banner batch: n={batch.N}, " +
                          (batch.EventName == BannerImpressionBatcher.CrossPromoEventName
                              ? $"paid_app_id={batch.PaidAppId}, "
                              : $"network={batch.Network}, ad_unit={batch.AdUnit}, revenue_known={batch.RevenueKnown}, ") +
                          $"device_id_hash={batch.DeviceIdHash}, ts={batch.FirstTs}, event_id={eventId}");
            }

            // Убрать пачки из буфера и поставить события в очередь — одной записью на диск:
            // TryEnqueueAll сохраняет PlayerPrefs целиком, и падение между двумя шагами не
            // потеряет и не удвоит показы.
            SaveBannerBatches(save: false);
            int queued = AnalyticsEventQueue.TryEnqueueAll(bodies, out int evicted);
            if (queued < bodies.Count)
                Debug.LogWarning($"{Tag} Event queue full of regular events, {bodies.Count - queued} banner batch event(s) not queued");
            if (evicted > 0)
                Debug.LogWarning($"{Tag} Queuing banner batches evicted {evicted} queued event(s)");

            if (!sendNow || !IsInternetAvailable())
                return;

            for (int i = 0; i < bodies.Count; i++)
                StartCoroutine(SendBannerBatchEvent(bodies[i], eventIds[i]));
        }

        private IEnumerator SendBannerBatchEvent(string json, string eventId)
        {
            // Без finally: остановленная корутина его не выполнит, счётчик обнуляет ResetTransientState.
            _bannerSendsInFlight++;
            yield return SendEventWithRetry(json, eventId, enqueue: false);
            _bannerSendsInFlight--;
        }

        /// <summary>
        /// Досылает очередь, если в ней застряло баннерное событие после транзиентного сбоя. Пока
        /// оно там, <see cref="FlushBannerBatches"/> не закрывает пачки по окну. Ничего не делает,
        /// если отправка таймера ещё в полёте (это не застрявшее событие) или флаш уже идёт.
        /// </summary>
        private void RetryUndeliveredBannerEvents()
        {
            if (!Enabled || !IsReady || _flushing || _bannerSendsInFlight > 0 || !IsInternetAvailable())
                return;

            AnalyticsEventQueue.GetBannerBudget(out int queuedBanner, out _);
            if (queuedBanner == 0)
                return;

            Debug.Log($"{Tag} {queuedBanner} undelivered banner event(s) in queue — retrying queue flush");
            StartCoroutine(FlushQueue());
        }

        /// <summary>
        /// Досылает очередь, пока в ней лежит критичное событие (покупка мини-игры или клик,
        /// который её начал). Обычное событие после сбоя ждёт паузы, фокуса или запуска; покупке
        /// столько ждать нельзя. Ничего не делает, если первая отправка ещё в полёте, флаш уже идёт
        /// или бэкенд не настроен (тогда повтор заведомо ничего не доставит).
        /// </summary>
        private void RetryUndeliveredCriticalEvents()
        {
            if (!Enabled || !IsReady || _flushing || _criticalSendsInFlight > 0 || !IsInternetAvailable())
                return;
            if (string.IsNullOrEmpty(_baseUrl) || string.IsNullOrEmpty(_apiKey))
                return;
            if (!AnalyticsEventQueue.HasCriticalEvents())
                return;

            Debug.Log($"{Tag} Undelivered critical event(s) in queue — retrying queue flush");
            StartCoroutine(FlushQueue());
        }

        private void EnsureBannerBatchesLoaded()
        {
            if (_bannerBatchesLoaded)
                return;
            _bannerBatchesLoaded = true;

            string raw = PlayerPrefs.GetString(BannerBatchesKey, "");
            if (string.IsNullOrEmpty(raw))
                return;

            try
            {
                var state = JsonUtility.FromJson<BannerBatchState>(raw);
                // Пачка прошлого процесса без идентичности не получает идентичность новой сессии —
                // как ранний клик в очереди: уходит с 'unattributed'.
                int dropped = _bannerBatches.Restore(state?.Items, UnattributedDeviceId, MinTimestampMs);
                Debug.Log($"{Tag} Restored {_bannerBatches.Count} pending banner batch(es), dropped {dropped} (invalid or over the cap)");
            }
            catch (Exception e)
            {
                Debug.LogWarning($"{Tag} Pending banner batches unreadable, dropped: {e.Message}");
                PlayerPrefs.DeleteKey(BannerBatchesKey);
                PlayerPrefs.Save();
            }
        }

        private void SaveBannerBatches(bool save = true)
        {
            if (_bannerBatches.IsEmpty)
                PlayerPrefs.DeleteKey(BannerBatchesKey);
            else
                PlayerPrefs.SetString(BannerBatchesKey,
                    JsonUtility.ToJson(new BannerBatchState { Items = _bannerBatches.Snapshot() }));

            if (save)
                PlayerPrefs.Save();
        }

        // Internal for EditMode tests.
        internal static string BuildBannerBatchJson(BannerImpressionBatch batch, string eventId)
        {
            // Группа и поля контекста — из пачки, а не текущие: показы копились раньше, возможно
            // в прошлой сессии. Пустая строка (в том числе у пачек до 1.1.0) — поля нет.
            string abGroup = batch.AbGroup ?? string.Empty;

            if (batch.EventName == BannerImpressionBatcher.MediationEventName)
            {
                // revenue — сумма за все n показов. Показы с неизвестной выручкой собраны в
                // отдельную пачку и уходят с -1, как одиночный показ MAX без выручки.
                double revenue = batch.RevenueKnown
                    ? BannerImpressionBatcher.ToUsd(batch.RevenuePicoUsd)
                    : UnknownRevenue;
                return BuildMediationEventJson(batch.EventName, batch.Network, batch.AdUnit, BannerPlacement,
                    revenue, batch.RevenuePrecision, AppId, batch.DeviceIdHash, batch.FirstTs, eventId, batch.N, abGroup);
            }

            var context = new CrossPromoEventContext
            {
                Mode = batch.Mode,
                CreativeTitle = batch.CreativeTitle,
                DonorMiniGame = batch.DonorMiniGame,
            };
            return BuildCrossPromoEventJson(batch.EventName, batch.PaidAppId, AppId, batch.DeviceIdHash,
                batch.FirstTs, eventId, BannerPlacement, batch.N, context, abGroup);
        }

        /// <summary>
        /// Связка device ↔ Amazon-покупатель (ТЗ «связка покупок и источника трафика», задача 1).
        /// Вызывается из InAppPurchaseModule через AmznGoDSDKCore по завершении полной сверки
        /// GetPurchaseUpdates — receiptIds уже содержит чеки ВСЕХ страниц. Фоновая, ничего не
        /// блокирует; дедуп по хешу связки, отправка заново только при появлении нового чека.
        /// </summary>
        public void TrackIapLink(string amazonUserId, IReadOnlyList<string> receiptIds)
        {
            if (!Enabled)
                return;

            if (string.IsNullOrEmpty(amazonUserId))
            {
                Debug.LogWarning($"{Tag} iap_link skipped — amazon_user_id is empty");
                return;
            }

            // ts фиксируем сразу, как в TrackImpression: ожидание резолва device_id не
            // должно сдвигать время события.
            long ts = GetTimestampMs();
            if (ts < MinTimestampMs)
                return;

            // Копия + сортировка: канонический порядок нужен хешу идемпотентности, чтобы
            // одинаковый набор чеков в другом порядке страниц не считался новой связкой.
            var ids = new List<string>(receiptIds?.Count ?? 0);
            if (receiptIds != null)
                foreach (var id in receiptIds)
                    if (!string.IsNullOrEmpty(id))
                        ids.Add(id);
            ids.Sort(StringComparer.Ordinal);

            StartCoroutine(TrackIapLinkRoutine(amazonUserId, ids, ts));
        }

        private IEnumerator TrackIapLinkRoutine(string amazonUserId, List<string> receiptIds, long ts)
        {
            yield return WaitUntilDeviceIdResolved();

            // В отличие от cp-событий, с сентинелом НЕ отправляем: 'unattributed' общий для
            // многих устройств, такая связка бесполезна и вредна. Хеш не пишем — сверка
            // перезапустится (форграунд/следующий старт) и попробует снова.
            if (!_deviceIdResolved || string.IsNullOrEmpty(_deviceIdHash))
            {
                Debug.LogWarning($"{Tag} iap_link skipped — no Fire ID (would be '{UnattributedDeviceId}'), will retry on next reconcile");
                yield break;
            }

            string deviceIdHash = _deviceIdHash;
            string linkHash = ComputeIapLinkHash(deviceIdHash, amazonUserId, receiptIds);

            if (PlayerPrefs.GetString(IapLinkHashKey, "") == linkHash)
            {
                Debug.Log($"{Tag} iap_link already delivered (hash unchanged), skipping");
                yield break;
            }

            if (_iapLinkInFlightHash == linkHash)
                yield break;
            _iapLinkInFlightHash = linkHash;

            string eventId = NewEventId();
            string json = BuildIapLinkJson(amazonUserId, receiptIds, deviceIdHash, ts, eventId);
            Debug.Log($"{Tag} >>> iap_link: amazon_user_id={amazonUserId}, receipts={receiptIds.Count}, device_id_hash={deviceIdHash}, ts={ts}, event_id={eventId}");

            var outcome = SendOutcome.Retry;
            yield return SendEventWithRetry(json, eventId, o => outcome = o);
            if (_iapLinkInFlightHash == linkHash)
                _iapLinkInFlightHash = null;

            if (outcome == SendOutcome.Delivered)
            {
                PlayerPrefs.SetString(IapLinkHashKey, linkHash);
                PlayerPrefs.Save();
                Debug.Log($"{Tag} iap_link confirmed, idempotency hash saved");
            }
            else
            {
                // Транзиент: событие уже в очереди и доедет флашем, но хеш не записан —
                // следующая сверка отправит связку заново. Дубль снимает идемпотентный
                // апсерт на бэкенде. Rejected залогирован в SendEventWithRetry.
                Debug.LogWarning($"{Tag} iap_link not confirmed ({outcome}) — hash NOT saved, will resend");
            }
        }

        // ---------- Мини-игры за IAP и хаб (1.1.0) ----------
        //
        // Все события ниже фиксируют ts, группу и свои поля в момент вызова и встают в очередь
        // синхронно, до любого ожидания; отправка — корутиной по образцу cp_click: дождаться
        // device_id, подменить JSON в очереди (ReplaceExact) и отправить без повторной постановки.
        // С сентинелом 'unattributed' они уходят (в отличие от iap_link): цепочку держат click_id
        // и receipt_id, а не устройство.

        /// <summary>
        /// Клик, после которого начнётся покупка мини-игры: креатив в режиме <c>iap</c> или UNLOCK
        /// в хабе. Событие собирается с текущим device_id_hash (или сентинелом) и ставится в
        /// очередь до возврата из метода; ждать отправки перед покупкой не нужно.
        /// </summary>
        /// <returns>true — клик в очереди.</returns>
        public bool EnqueueCrossPromoClick(string paidAppId, string placement, CrossPromoEventContext context)
        {
            if (!Enabled)
                return false;

            string resolvedPaidAppId = ResolvePaidAppId(paidAppId, context);
            if (string.IsNullOrEmpty(resolvedPaidAppId))
            {
                Debug.LogWarning($"{Tag} cp_click skipped — no paid_app_id (param={paidAppId}, default={_defaultPromotedAppId})");
                return false;
            }

            if (!TryGetClickTimestamp(context, out long ts, out bool clockBad))
                return false;

            string eventId = NewEventId();
            string donorAppId = AppId;
            string abGroup = s_abGroup ?? string.Empty;
            return QueueAndSend("cp_click", eventId, IsIapMode(context),
                deviceIdHash => BuildCrossPromoEventJson("cp_click", resolvedPaidAppId, donorAppId, deviceIdHash,
                    ts, eventId, placement, 0, context, abGroup, clockBad));
        }

        /// <summary>
        /// <c>cp_iap_purchase_start</c>: вызов покупки мини-игры ушёл в Amazon. Критичное событие.
        /// </summary>
        /// <returns>true — событие в очереди.</returns>
        public bool TrackIapPurchaseStart(IapPurchaseEventData data)
        {
            if (!Enabled || data == null)
                return false;

            long ts = ResolveCriticalTimestamp(GetTimestampMs(), 0L, out bool clockBad);
            string eventId = NewEventId();
            string appId = AppId;
            string fields = BuildIapPurchaseStartFields(data, Debug.isDebugBuild);
            string abGroup = data.AbGroup ?? s_abGroup ?? string.Empty;
            return QueueAndSend("cp_iap_purchase_start", eventId, true,
                deviceIdHash => BuildAppEventJson("cp_iap_purchase_start", eventId, appId, deviceIdHash,
                    fields, abGroup, clockBad, ts));
        }

        /// <summary>
        /// <c>cp_iap_purchase_result</c>: исход попытки покупки мини-игры, чек из сверки или
        /// <c>no_response</c>. Критичное событие; результат с <c>receipt_id</c> очередь принимает всегда.
        /// </summary>
        /// <returns>true — событие в очереди. По нему вызывающий ставит отметку «чек отчитан».</returns>
        public bool TrackIapPurchaseResult(IapPurchaseEventData data)
        {
            if (!Enabled || data == null)
                return false;

            long ts = ResolveCriticalTimestamp(GetTimestampMs(), data.PurchaseDateMs, out bool clockBad);
            string eventId = NewEventId();
            string appId = AppId;
            string fields = BuildIapPurchaseResultFields(data, Debug.isDebugBuild);
            string abGroup = data.AbGroup ?? s_abGroup ?? string.Empty;
            return QueueAndSend("cp_iap_purchase_result", eventId, true,
                deviceIdHash => BuildAppEventJson("cp_iap_purchase_result", eventId, appId, deviceIdHash,
                    fields, abGroup, clockBad, ts));
        }

        /// <summary><c>cp_hub_open</c>: экран хаба стал видимым.</summary>
        public void TrackHubOpen(HubOpenEventData data)
        {
            if (!Enabled || data == null)
                return;

            long ts = GetTimestampMs();
            if (ts < MinTimestampMs)
                return;

            string eventId = NewEventId();
            string appId = AppId;
            string fields = BuildHubOpenFields(data);
            string abGroup = s_abGroup ?? string.Empty;
            QueueAndSend("cp_hub_open", eventId, false,
                deviceIdHash => BuildAppEventJson("cp_hub_open", eventId, appId, deviceIdHash, fields, abGroup, false, ts));
        }

        /// <summary><c>cp_minigame_enter</c>: игрок вошёл в мини-игру.</summary>
        public void TrackMiniGameEnter(MiniGamePlayEventData data)
        {
            if (!Enabled || data == null)
                return;

            long ts = GetTimestampMs();
            if (ts < MinTimestampMs)
                return;

            string eventId = NewEventId();
            string appId = AppId;
            string fields = BuildMiniGameEnterFields(data);
            string abGroup = data.AbGroup ?? s_abGroup ?? string.Empty;
            QueueAndSend("cp_minigame_enter", eventId, false,
                deviceIdHash => BuildAppEventJson("cp_minigame_enter", eventId, appId, deviceIdHash, fields, abGroup, false, ts));
        }

        /// <summary>
        /// <c>cp_minigame_exit</c>: игрок вышел из мини-игры. После убийства приложения событие
        /// отправляет следующий запуск: тогда <c>ts</c> — время последней паузы
        /// (<see cref="MiniGamePlayEventData.TsOverrideMs"/>), а группа — сохранённая при входе.
        /// </summary>
        public void TrackMiniGameExit(MiniGamePlayEventData data)
        {
            if (!Enabled || data == null)
                return;

            long ts = data.TsOverrideMs != 0L ? data.TsOverrideMs : GetTimestampMs();
            if (ts < MinTimestampMs)
                return;

            string eventId = NewEventId();
            string appId = AppId;
            string fields = BuildMiniGameExitFields(data);
            string abGroup = data.AbGroup ?? s_abGroup ?? string.Empty;
            QueueAndSend("cp_minigame_exit", eventId, false,
                deviceIdHash => BuildAppEventJson("cp_minigame_exit", eventId, appId, deviceIdHash, fields, abGroup, false, ts));
        }

        /// <summary>
        /// Ставит событие в очередь сразу, с идентичностью этого момента, и запускает отправку.
        /// <paramref name="buildJson"/> строит JSON по device_id_hash: его зовут дважды — сейчас и
        /// после резолва device_id, поэтому всё остальное в событии должно быть уже зафиксировано.
        /// </summary>
        /// <returns>true — событие в очереди.</returns>
        private bool QueueAndSend(string eventName, string eventId, bool critical, Func<string, string> buildJson)
        {
            string pendingJson = buildJson(EventDeviceIdHash);
            if (!AnalyticsEventQueue.TryEnqueue(pendingJson))
            {
                if (critical)
                    Debug.LogError($"{Tag} {eventName} NOT queued — the event queue is full (event_id={eventId}): {pendingJson}");
                else
                    Debug.LogWarning($"{Tag} {eventName} not queued — the event queue is full (event_id={eventId})");
                return false;
            }

            Debug.Log($"{Tag} >>> {eventName} queued: event_id={eventId}, body: {pendingJson}");

            // Выключенный объект корутину не запустит. Событие уже на диске — его отправит флаш очереди.
            if (!isActiveAndEnabled)
                return true;

            _preparingEventBodies.Add(pendingJson);
            StartCoroutine(SendQueuedEvent(eventId, critical, pendingJson, buildJson));
            return true;
        }

        private IEnumerator SendQueuedEvent(string eventId, bool critical, string pendingJson, Func<string, string> buildJson)
        {
            string json;
            try
            {
                yield return WaitUntilDeviceIdResolved();
                json = buildJson(EventDeviceIdHash);
                if (!AnalyticsEventQueue.ReplaceExact(pendingJson, json))
                    yield break; // An evicted/completed event must not be reinserted.
            }
            finally
            {
                _preparingEventBodies.Remove(pendingJson);
            }

            // Без finally: остановленная корутина его не выполнит, счётчик обнуляет ResetTransientState.
            if (critical)
                _criticalSendsInFlight++;
            yield return SendEventWithRetry(json, eventId, enqueue: false);
            if (critical)
                _criticalSendsInFlight--;
        }

        /// <summary>
        /// Источник трафика (ТЗ, задача 2): опрашивает Adjust.GetAttribution с ретраями —
        /// паттерн DeviceIdProvider.RequestDeviceId — и шлёт событие attribution, когда
        /// атрибуция появилась. Реатрибуция (смена TrackerToken) отправляется заново.
        /// </summary>
        private IEnumerator ResolveAndSendAttribution()
        {
            if (_attributionRoutineRunning)
                yield break;

            _attributionRoutineRunning = true;
            yield return ResolveAndSendAttributionInner();
            _attributionRoutineRunning = false;
        }

        private IEnumerator ResolveAndSendAttributionInner()
        {
#if AMZN_ADJUST_ENABLED
            var adjust = SdkModuleRegistry.Get<AdjustModule>();
            if (adjust == null || !adjust.Enabled || !adjust.IsSdkInitialized) yield break;
            yield return WaitUntilDeviceIdResolved();

            // Как у iap_link: с сентинелом не шлём, токен не пишем — добор на форграунде
            // и следующем запуске.
            if (!_deviceIdResolved || string.IsNullOrEmpty(_deviceIdHash))
            {
                Debug.LogWarning($"{Tag} attribution skipped — no Fire ID (would be '{UnattributedDeviceId}')");
                yield break;
            }

            for (int i = 0; i < AttributionMaxAttempts; i++)
            {
                RequestAttribution();

                // WaitForSecondsRealtime — по уроку ResolveDeviceId: timeScale=0 на
                // интерстишеле не должен вешать опрос.
                yield return new WaitForSecondsRealtime(AttributionRetryIntervalSeconds);

                var a = _pendingAttribution;
                if (a == null || (string.IsNullOrEmpty(a.TrackerToken) && string.IsNullOrEmpty(a.Network)))
                    continue;

                // Identity can be refreshed while Adjust is resolving attribution.
                if (!_deviceIdResolved || string.IsNullOrEmpty(_deviceIdHash))
                    continue;
                string deviceIdHash = _deviceIdHash;
                string token = a.TrackerToken ?? string.Empty;
                string attributionKey = deviceIdHash + "|" + token;
                if (PlayerPrefs.GetString(AttributionTokenKey, null) == attributionKey)
                {
                    Debug.Log($"{Tag} attribution already delivered (tracker_token unchanged), skipping");
                    yield break;
                }

                long ts = GetTimestampMs();
                if (ts < MinTimestampMs)
                {
                    Debug.LogWarning($"{Tag} System clock appears incorrect (ts={ts}), skipping attribution");
                    yield break;
                }

                string eventId = NewEventId();
                string json = BuildAttributionJson(
                    a.Network, a.Campaign, a.Adgroup, a.Creative,
                    a.TrackerName, a.TrackerToken, a.CostAmount, a.CostCurrency,
                    deviceIdHash, ts, eventId);
                Debug.Log($"{Tag} >>> attribution: network={a.Network}, campaign={a.Campaign}, tracker_token={a.TrackerToken}, " +
                          $"cost={(a.CostAmount.HasValue ? a.CostAmount.Value.ToString(CultureInfo.InvariantCulture) : "null")} {a.CostCurrency}, " +
                          $"device_id_hash={deviceIdHash}, ts={ts}, event_id={eventId}");

                var outcome = SendOutcome.Retry;
                yield return SendEventWithRetry(json, eventId, o => outcome = o);

                if (outcome == SendOutcome.Delivered)
                {
                    PlayerPrefs.SetString(AttributionTokenKey, attributionKey);
                    PlayerPrefs.Save();
                    Debug.Log($"{Tag} attribution confirmed, tracker_token saved");
                }
                else
                {
                    Debug.LogWarning($"{Tag} attribution not confirmed ({outcome}) — token NOT saved, will resend");
                }

                // A foreground identity refresh may finish while this HTTP send is
                // running. RetryPending then sees our guard; service the new ID here.
                if (_deviceIdResolved && !string.IsNullOrEmpty(_deviceIdHash) && _deviceIdHash != deviceIdHash)
                {
                    i = -1;
                    continue;
                }
                yield break;
            }

            Debug.Log($"{Tag} attribution not resolved after {AttributionMaxAttempts} attempts — will retry on focus / next launch");
#else
            // Без Adjust источника атрибуции нет — событие attribution недоступно в этой сборке.
            Debug.Log($"{Tag} Adjust module disabled — attribution event unavailable");
            yield break;
#endif
        }

#if AMZN_ADJUST_ENABLED
        private void RequestAttribution()
        {
            try
            {
                AdjustSdk.Adjust.GetAttribution(attribution =>
                {
                    // null — атрибуция ещё не готова (типично сразу после установки),
                    // вердикт выносит цикл ретраев, как в DeviceIdProvider.
                    if (attribution != null)
                        _pendingAttribution = attribution;
                });
            }
            catch (Exception e)
            {
                Debug.LogWarning($"{Tag} Adjust.GetAttribution failed: {e.Message}");
            }
        }
#endif

        /// <summary>
        /// Ждёт резолва device_id (не дольше <see cref="DeviceIdWaitForEventSeconds"/>). Если так
        /// и не резолвился — событие всё равно уйдёт, но с device_id_hash='unattributed': это
        /// лучше, чем потерять его целиком.
        /// </summary>
        private IEnumerator WaitUntilDeviceIdResolved()
        {
            if (_deviceIdResolved)
                yield break;

            float deadline = Time.realtimeSinceStartup + DeviceIdWaitForEventSeconds;
            while (!_deviceIdResolved && Time.realtimeSinceStartup < deadline)
                yield return null;

            if (!_deviceIdResolved)
                Debug.LogWarning($"{Tag} device_id not resolved after {DeviceIdWaitForEventSeconds}s — sending event with '{UnattributedDeviceId}'");
        }

        private IEnumerator SendEventWithRetry(string json, string eventId, Action<SendOutcome> onResult = null,
            bool enqueue = true)
        {
            // Сначала кладём на диск, потом отправляем. Тогда, чем бы отправка ни закончилась
            // — в том числе если приложение убьют на середине запроса (игрок ушёл в стор) —
            // событие не пропадёт: оно уже в очереди и уйдёт при следующем запуске.
            // Дубли на бэкенде отсекаются по event_id.
            if (enqueue)
                AnalyticsEventQueue.Enqueue(json);

            if (!IsInternetAvailable())
            {
                Debug.LogWarning($"{Tag} No internet, event kept in queue (event_id={eventId})");
                onResult?.Invoke(SendOutcome.Retry);
                yield break;
            }

            var outcome = SendOutcome.Retry;
            yield return SendEvent(json, o => outcome = o);

            if (outcome == SendOutcome.Delivered || outcome == SendOutcome.Rejected)
            {
                // Удаляем из очереди ТОЛЬКО когда точно решено: доставлено (2xx) или
                // отвергнуто по существу (повтор не поможет). Транзиентный сбой оставляет
                // событие в очереди для ретрая при следующем флаше.
                AnalyticsEventQueue.Remove(eventId);
                if (outcome == SendOutcome.Rejected)
                    Debug.LogError($"{Tag} Event rejected by backend, dropped from queue (event_id={eventId}): {json}");
            }
            else
            {
                Debug.LogWarning($"{Tag} Send failed (transient), event stays in queue for retry (event_id={eventId})");
            }

            // Исход нужен вызывающим, которые пишут флаги идемпотентности только по
            // подтверждённой доставке (iap_link, attribution). Доставка транзиентного
            // события ПОЗЖЕ через FlushQueue сюда не попадает — это осознанно: флаг не
            // запишется, событие уйдёт повторно, дубль снимет идемпотентный апсерт бэкенда.
            onResult?.Invoke(outcome);
        }

        /// <summary>Что делать с событием после попытки отправки.</summary>
        private enum SendOutcome
        {
            /// <summary>HTTP 2xx — бэкенд принял событие.</summary>
            Delivered,

            /// <summary>Транзиентный сбой (сеть, 5xx, 401/403/408/429) — событие нужно повторить.</summary>
            Retry,

            /// <summary>Бэкенд отверг событие по существу (400/404/422) — повтор не поможет, дропаем.</summary>
            Rejected
        }

        private IEnumerator SendEvent(string jsonBody, Action<SendOutcome> onResult)
        {
            if (string.IsNullOrEmpty(_baseUrl) || string.IsNullOrEmpty(_apiKey))
            {
                if (AnalyticsEventQueue.IsCritical(jsonBody))
                {
                    // Событие покупки мини-игры из-за битого конфига не теряем: Retry оставляет его в
                    // очереди до исправления настроек. Ошибка об этом — один раз, в Construct.
                    Debug.LogWarning($"{Tag} SendEvent postponed — baseUrl or apiKey is empty, critical event stays in queue");
                    onResult?.Invoke(SendOutcome.Retry);
                    yield break;
                }

                // Конфиг битый — повторы не помогут и только забьют очередь.
                Debug.LogError($"{Tag} SendEvent aborted — baseUrl or apiKey is empty");
                onResult?.Invoke(SendOutcome.Rejected);
                yield break;
            }

            Debug.Log($"{Tag} POST {_baseUrl}/v1/events — body: {jsonBody}");

            using (var request = new UnityWebRequest(_baseUrl + "/v1/events", "POST"))
            {
                byte[] bodyRaw = Encoding.UTF8.GetBytes(jsonBody);
                request.uploadHandler = new UploadHandlerRaw(bodyRaw);
                request.downloadHandler = new DownloadHandlerBuffer();
                request.SetRequestHeader("Content-Type", "application/json");
                request.SetRequestHeader("x-api-key", _apiKey);
                request.timeout = HttpTimeoutSeconds;   // иначе зависший сокет держит корутину вечно

                yield return request.SendWebRequest();

                // Попутное наблюдение доверенного времени для периодов подписки (ТЗ IAP-14):
                // заголовок Date есть в любом ответе по RFC, включая ошибочные.
                SdkTrustedTime.OfferHttpDate(request.GetResponseHeader("Date"));

                long code = request.responseCode;

                if (request.result == UnityWebRequest.Result.Success)
                {
                    Debug.Log($"{Tag} <<< HTTP {code} OK: {request.downloadHandler.text}");
                    onResult?.Invoke(SendOutcome.Delivered);
                }
                else if (IsTransientHttpError(code))
                {
                    // 401/403 — почти всегда ротация или опечатка в API-ключе, чинится на бэкенде;
                    // 408/429 — таймаут и рейт-лимит. Всё это лечится повтором, поэтому НЕ считаем
                    // доставкой (иначе один сломанный ключ обнуляет воронку по всем устройствам).
                    Debug.LogWarning($"{Tag} <<< HTTP {code} (transient, will retry): {request.downloadHandler?.text}");
                    onResult?.Invoke(SendOutcome.Retry);
                }
                else if (code >= 400 && code < 500)
                {
                    Debug.LogWarning($"{Tag} <<< HTTP {code} (client error, not retrying): {request.downloadHandler?.text}");
                    onResult?.Invoke(SendOutcome.Rejected);
                }
                else
                {
                    Debug.LogWarning($"{Tag} <<< HTTP failed ({request.result}, code={code}): {request.error}");
                    onResult?.Invoke(SendOutcome.Retry);
                }
            }
        }

        // Internal for EditMode tests.
        internal static bool IsTransientHttpError(long code) =>
            code == 401 || code == 403 || code == 408 || code == 429;

        private IEnumerator FlushQueue()
        {
            if (_flushing)
                yield break;

            _flushing = true;

            // Сначала ЧИТАЕМ очередь, не очищая её. Событие удаляется поштучно и только
            // после подтверждённой доставки/отказа. Раньше очередь очищалась ДО отправки
            // (DequeueAll) — если приложение убивали в середине флаша, пропадала вся пачка.
            var events = AnalyticsEventQueue.Peek();
            if (events == null || events.Count == 0)
            {
                _flushing = false;
                yield break;
            }

            if (!IsInternetAvailable())
            {
                Debug.LogWarning($"{Tag} FlushQueue: no internet, {events.Count} events remain in queue");
                _flushing = false;
                yield break;
            }

            Debug.Log($"{Tag} FlushQueue: sending {events.Count} queued events...");

            int delivered = 0;
            int rejected = 0;
            int remaining = 0;

            for (int i = 0; i < events.Count; i++)
            {
                // The snapshot can outlive a click's identity enrichment or removal.
                if (_preparingEventBodies.Contains(events[i]) || !AnalyticsEventQueue.ContainsExact(events[i]))
                    continue;
                var outcome = SendOutcome.Retry;
                yield return SendEvent(events[i], o => outcome = o);

                switch (outcome)
                {
                    case SendOutcome.Delivered:
                        AnalyticsEventQueue.RemoveExact(events[i]);
                        delivered++;
                        break;
                    case SendOutcome.Rejected:
                        // Отвергнутое по существу выкидываем, иначе навсегда заблокирует очередь.
                        AnalyticsEventQueue.RemoveExact(events[i]);
                        rejected++;
                        break;
                    default:
                        // Первый транзиентный сбой останавливает флаш: сеть/бэкенд лежат.
                        // Остальные события остаются в очереди нетронутыми.
                        remaining = events.Count - i;
                        Debug.Log($"{Tag} FlushQueue stopped (transient): {delivered} sent, {rejected} rejected, {remaining} remaining");
                        _flushing = false;
                        yield break;
                }
            }

            Debug.Log($"{Tag} FlushQueue complete: {delivered} sent, {rejected} rejected, 0 remaining");
            _flushing = false;
        }

        private void OnApplicationFocus(bool hasFocus)
        {
            // Пачки баннерных показов на потере фокуса не закрываются. Каждая уже привязана к
            // идентичности момента показа, так что перепроверка Fire ID на возврате их не трогает,
            // и они на диске. Закрытие всех ключей на каждом интерстишеле, диалоге или шторке
            // давало бы по запросу на paid_app_id с n≈1 — почти столько же запросов, сколько в 1.0.8.
            if (hasFocus && IsReady && !_identityRefreshRunning)
            {
                // The user may have reset the advertising ID while outside the app.
                // Refresh even offline; a previously cached ID must not survive a reset.
                StartCoroutine(RefreshIdentityAndRetry());
            }
        }

        private IEnumerator RefreshIdentityAndRetry()
        {
            _identityRefreshRunning = true;
            try
            {
                _deviceIdHash = null;
                _deviceIdResolved = false;
                DeviceIdProvider.BeginSession();
                yield return ResolveDeviceId();
            }
            finally
            {
                _identityRefreshRunning = false;
            }
            if (IsInternetAvailable())
                yield return RetryPending();
        }

        private void OnApplicationPause(bool pauseStatus)
        {
            // Игрок уходит в стор → Android шлёт OnApplicationPause(true). Пробуем дослать
            // очередь прямо сейчас: возврата (focus) можно не дождаться — ушедший в стор
            // часто не возвращается. Даже если запрос не успеет — событие уже на диске
            // (enqueue-first), так что не потеряется.
            // Пачки баннерных показов с истёкшим окном закрываются ДО флаша, чтобы попасть в его
            // снимок очереди (таймер на паузе стоит). Остальные не закрываются досрочно: пауза
            // случается на каждом полноэкранном объявлении и покупке, а незакрытая пачка и так на
            // диске и уйдёт по окну после возврата или на следующем запуске.
            if (pauseStatus)
                FlushBannerBatches(BannerBatchFlush.Due, sendNow: false);

            if (pauseStatus && IsReady && IsInternetAvailable())
            {
                Debug.Log($"{Tag} App paused — flushing queued events");
                StartCoroutine(FlushQueue());
            }
        }

        private void OnApplicationQuit()
        {
            // Отправить уже не успеем: закрываем привязанные пачки в очередь, её дошлёт следующий
            // запуск. Непривязанные остаются в буфере на диске.
            FlushBannerBatches(BannerBatchFlush.All, sendNow: false);
        }

        /// <summary>
        /// Досылает всё, что не ушло: first_open (если флаг так и не выставлен) и очередь событий.
        /// </summary>
        private IEnumerator RetryPending()
        {
            if (!_firstOpenInFlight)
            {
                _firstOpenInFlight = true;
                yield return TrySendFirstOpen();
                _firstOpenInFlight = false;
            }

            // Добор атрибуции: на старте она могла не резолвиться (нет сети, Adjust не
            // успел). Корутина сама выйдет мгновенно, если токен уже доставлен.
            if (!_attributionRoutineRunning)
                StartCoroutine(ResolveAndSendAttribution());

            yield return FlushQueue();
        }

        private static bool IsInternetAvailable() =>
            Application.internetReachability != NetworkReachability.NotReachable;

        private static long GetTimestampMs() =>
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // installerName на Android ходит в PackageManager через JNI. Сбой не должен стоить
        // first_open — тогда событие просто уйдёт без поля installer.
        private static string GetInstallerName()
        {
            try
            {
                return Application.installerName;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"{Tag} Application.installerName failed: {e.Message}");
                return null;
            }
        }

        /// <summary>Случайный идентификатор события: и для удаления из очереди, и для дедупа
        /// на бэкенде (в т.ч. чтобы enqueue-first не породил дубли при повторной отправке).</summary>
        private static string NewEventId() => Guid.NewGuid().ToString("N");

        /// <summary>
        /// Версии сборки — в каждом событии с 1.0.9: по ним бэкенд и BI отличают сборки игр.
        /// Стоят непосредственно перед <c>ts</c>, который остаётся последним полем.
        /// </summary>
        /// <param name="abGroup">Группа теста для поля <c>ab_group</c> перед <c>sdk_version</c>: null —
        /// текущая (<see cref="SetAbGroup"/>), пустая строка — поля нет. Явная группа нужна событиям,
        /// которые относятся к прошлому: результату покупки, выходу после убийства приложения и
        /// баннерным пачкам.</param>
        /// <param name="clockBad">Поле <c>clock_bad</c>: <c>ts</c> взят не с часов устройства.</param>
        private static string BuildVersionFields(string abGroup = null, bool clockBad = false) =>
            BuildAbGroupField(abGroup) +
            (clockBad ? "\"clock_bad\":true," : string.Empty) +
            BuildIdentityContextFields() +
            $"\"sdk_version\":\"{EscapeJson(SdkPackageVersion.Value)}\"," +
            $"\"app_version\":\"{EscapeJson(AppVersion)}\",";

        private static string BuildAbGroupField(string abGroup)
        {
            string group = abGroup ?? s_abGroup;
            return string.IsNullOrEmpty(group) ? string.Empty : $"\"ab_group\":\"{EscapeJson(group)}\",";
        }

        /// <summary>Необязательное строковое поле с запятой на конце; пустое не пишется совсем.</summary>
        private static string BuildStringField(string name, string value) =>
            string.IsNullOrEmpty(value) ? string.Empty : $"\"{name}\":\"{EscapeJson(value)}\",";

        /// <summary>Необязательное целое поле (время в мс); пишется только положительное.</summary>
        private static string BuildPositiveLongField(string name, long value) =>
            value > 0L ? $"\"{name}\":{value.ToString(CultureInfo.InvariantCulture)}," : string.Empty;

        private static string BuildIntField(string name, int value) =>
            $"\"{name}\":{value.ToString(CultureInfo.InvariantCulture)},";

        private static string BuildBoolField(string name, bool value) =>
            $"\"{name}\":{(value ? "true" : "false")},";

        /// <summary>
        /// <c>price_usd_sdk</c> — базовая цена из настроек сборки; 0 (не задана), NaN и бесконечность
        /// поля не дают. InvariantCulture обязателен: локаль с запятой сломала бы JSON.
        /// </summary>
        private static string BuildPriceUsdField(float priceUsd) =>
            priceUsd > 0f && !float.IsInfinity(priceUsd)
                ? $"\"price_usd_sdk\":{priceUsd.ToString("R", CultureInfo.InvariantCulture)},"
                : string.Empty;

        /// <summary>
        /// <c>child_profile</c> and <c>install_id</c>, right before <c>sdk_version</c>, in the events
        /// of a session without a Fire ID (see <see cref="ApplyIdentityContext"/>). Empty otherwise:
        /// the payload is then the same as before these fields existed.
        /// </summary>
        private static string BuildIdentityContextFields() =>
            (s_childProfile ? "\"child_profile\":true," : string.Empty) +
            (string.IsNullOrEmpty(s_installId) ? string.Empty : $"\"install_id\":\"{EscapeJson(s_installId)}\",");

        /// <summary>Поле <c>n</c> склеенных баннерных показов; у одиночных событий его нет.</summary>
        private static string BuildCountField(int count) =>
            count > 0 ? $"\"n\":{count.ToString(CultureInfo.InvariantCulture)}," : string.Empty;

        /// <param name="claimFields">Готовые фрагменты <see cref="FirstOpenClaim.BuildJsonFields"/> и
        /// <see cref="GameProfile.BuildJsonFields"/> подряд (поля с запятой на конце).</param>
        // Internal for EditMode tests.
        internal static string BuildFirstOpenJson(
            string eventName, string appId, string appType, string deviceIdHash, long ts, string eventId, string claimFields,
            string abGroup = null)
        {
            return "{" +
                   $"\"event_name\":\"{EscapeJson(eventName)}\"," +
                   $"\"event_id\":\"{EscapeJson(eventId)}\"," +
                   $"\"app_id\":\"{EscapeJson(appId)}\"," +
                   $"\"app_type\":\"{EscapeJson(appType)}\"," +
                   $"\"device_id_hash\":\"{EscapeJson(deviceIdHash)}\"," +
                   claimFields +
                   BuildVersionFields(abGroup) +
                   $"\"ts\":{ts}" +
                   "}";
        }

        /// <param name="count">Число показов в склеенном баннерном событии (поле <c>n</c>); 0 — одиночное событие без поля.</param>
        // Internal for EditMode tests.
        internal static string BuildCrossPromoEventJson(
            string eventName, string paidAppId, string donorAppId, string deviceIdHash, long ts, string eventId, string placement,
            int count = 0) =>
            BuildCrossPromoEventJson(eventName, paidAppId, donorAppId, deviceIdHash, ts, eventId, placement, count,
                default(CrossPromoEventContext));

        /// <summary>
        /// То же с контекстом (с 1.1.0): <c>mode</c>, <c>click_id</c>, <c>creative_title</c>,
        /// <c>donor_minigame</c>, <c>hub_source</c>, <c>hub_open_id</c> — после <c>placement</c> и
        /// <c>n</c>. Контекст без <see cref="CrossPromoEventContext.Mode"/> не даёт ни одного поля:
        /// payload тот же, что у перегрузки без контекста.
        /// </summary>
        /// <param name="abGroup">См. <see cref="BuildVersionFields"/>: null — текущая группа, "" — без группы.</param>
        /// <param name="clockBad">Клик в режиме <c>iap</c> при неверных часах устройства.</param>
        // Internal for EditMode tests.
        internal static string BuildCrossPromoEventJson(
            string eventName, string paidAppId, string donorAppId, string deviceIdHash, long ts, string eventId, string placement,
            int count, CrossPromoEventContext context, string abGroup = null, bool clockBad = false)
        {
            // Старые вызовы без плейсмента сохраняют прежний payload. Очередь хранит
            // готовый JSON, поэтому плейсмент баннера сохранится и при повторной отправке.
            string placementField = string.IsNullOrWhiteSpace(placement)
                ? string.Empty
                : $"\"placement\":\"{EscapeJson(placement)}\",";

            return "{" +
                   $"\"event_name\":\"{EscapeJson(eventName)}\"," +
                   $"\"event_id\":\"{EscapeJson(eventId)}\"," +
                   $"\"paid_app_id\":\"{EscapeJson(paidAppId)}\"," +
                   $"\"donor_app_id\":\"{EscapeJson(donorAppId)}\"," +
                   $"\"device_id_hash\":\"{EscapeJson(deviceIdHash)}\"," +
                   placementField +
                   BuildCountField(count) +
                   BuildCrossPromoContextFields(context) +
                   BuildVersionFields(abGroup, clockBad) +
                   $"\"ts\":{ts}" +
                   "}";
        }

        private static string BuildCrossPromoContextFields(CrossPromoEventContext context)
        {
            if (!context.HasValue)
                return string.Empty;

            return BuildStringField("mode", context.Mode) +
                   BuildStringField("click_id", context.ClickId) +
                   BuildStringField("creative_title", context.CreativeTitle) +
                   BuildStringField("donor_minigame", context.DonorMiniGame) +
                   BuildStringField("hub_source", context.HubSource) +
                   BuildStringField("hub_open_id", context.HubOpenId);
        }

        /// <summary>
        /// Схема показа/клика медиации. <c>revenue</c> — числом, а не строкой: на бэкенде это
        /// сумма, и приводить её из строки к числу пришлось бы в каждом запросе.
        /// InvariantCulture обязателен — локаль с запятой сломала бы JSON.
        /// У склеенного показа MAX-баннера (<paramref name="count"/> &gt; 0) <c>revenue</c> — сумма за все n показов.
        /// </summary>
        // Internal for EditMode tests.
        internal static string BuildMediationEventJson(
            string eventName, string network, string adUnit, string placement, double revenue, string precision,
            string appId, string deviceIdHash, long ts, string eventId, int count = 0, string abGroup = null)
        {
            // Форматируем до интерполяции — как в BuildAttributionJson: InvariantCulture
            // обязателен, локаль с запятой в разделителе сломала бы JSON. NaN и бесконечность
            // (возможны только из ручного вызова) дали бы голый литерал и невалидный JSON —
            // в протоколе неизвестная выручка это -1, как у MAX.
            string revenueText = double.IsNaN(revenue) || double.IsInfinity(revenue)
                ? UnknownRevenue.ToString("R", CultureInfo.InvariantCulture)
                : revenue.ToString("R", CultureInfo.InvariantCulture);

            return "{" +
                   $"\"event_name\":\"{EscapeJson(eventName)}\"," +
                   $"\"event_id\":\"{EscapeJson(eventId)}\"," +
                   $"\"app_id\":\"{EscapeJson(appId)}\"," +
                   $"\"device_id_hash\":\"{EscapeJson(deviceIdHash)}\"," +
                   $"\"network\":\"{EscapeJson(network ?? string.Empty)}\"," +
                   $"\"ad_unit\":\"{EscapeJson(adUnit ?? string.Empty)}\"," +
                   $"\"placement\":\"{EscapeJson(placement ?? string.Empty)}\"," +
                   $"\"revenue\":{revenueText}," +
                   $"\"revenue_precision\":\"{EscapeJson(precision ?? string.Empty)}\"," +
                   BuildCountField(count) +
                   BuildVersionFields(abGroup) +
                   $"\"ts\":{ts}" +
                   "}";
        }

        // Internal for EditMode tests.
        internal static string BuildIapLinkJson(
            string amazonUserId, List<string> receiptIds, string deviceIdHash, long ts, string eventId,
            string abGroup = null)
        {
            return "{" +
                   "\"event_name\":\"iap_link\"," +
                   $"\"event_id\":\"{EscapeJson(eventId)}\"," +
                   $"\"device_id_hash\":\"{EscapeJson(deviceIdHash)}\"," +
                   $"\"app_id\":\"{EscapeJson(AppId)}\"," +
                   $"\"amazon_user_id\":\"{EscapeJson(amazonUserId)}\"," +
                   $"\"receipt_ids\":{BuildJsonStringArray(receiptIds)}," +
                   BuildVersionFields(abGroup) +
                   $"\"ts\":{ts}" +
                   "}";
        }

        // Internal for EditMode tests.
        internal static string BuildAttributionJson(
            string network, string campaign, string adgroup, string creative,
            string trackerName, string trackerToken, double? costAmount, string costCurrency,
            string deviceIdHash, long ts, string eventId, string abGroup = null)
        {
            // cost_amount: голое null, не строка "null" и не 0 — ноль означал бы бесплатный
            // инсталл. InvariantCulture обязателен: локаль с запятой сломала бы JSON.
            string cost = costAmount.HasValue
                ? costAmount.Value.ToString("R", CultureInfo.InvariantCulture)
                : "null";

            return "{" +
                   "\"event_name\":\"attribution\"," +
                   $"\"event_id\":\"{EscapeJson(eventId)}\"," +
                   $"\"device_id_hash\":\"{EscapeJson(deviceIdHash)}\"," +
                   $"\"app_id\":\"{EscapeJson(AppId)}\"," +
                   $"\"network\":{JsonStringOrNull(network)}," +
                   $"\"campaign\":{JsonStringOrNull(campaign)}," +
                   $"\"adgroup\":{JsonStringOrNull(adgroup)}," +
                   $"\"creative\":{JsonStringOrNull(creative)}," +
                   $"\"tracker_name\":{JsonStringOrNull(trackerName)}," +
                   $"\"tracker_token\":{JsonStringOrNull(trackerToken)}," +
                   $"\"cost_amount\":{cost}," +
                   $"\"cost_currency\":{JsonStringOrNull(costCurrency)}," +
                   BuildVersionFields(abGroup) +
                   $"\"ts\":{ts}" +
                   "}";
        }

        // ---------- События мини-игр за IAP и хаба (1.1.0) ----------

        /// <summary>
        /// Общий каркас новых событий: <c>event_name</c>, <c>event_id</c>, <c>app_id</c>,
        /// <c>device_id_hash</c>, поля события, <c>ab_group</c>, <c>clock_bad</c>, версии и <c>ts</c>
        /// последним. <paramref name="eventFields"/> — готовые поля с запятой на конце.
        /// </summary>
        private static string BuildAppEventJson(
            string eventName, string eventId, string appId, string deviceIdHash, string eventFields,
            string abGroup, bool clockBad, long ts)
        {
            return "{" +
                   $"\"event_name\":\"{EscapeJson(eventName)}\"," +
                   $"\"event_id\":\"{EscapeJson(eventId)}\"," +
                   $"\"app_id\":\"{EscapeJson(appId)}\"," +
                   $"\"device_id_hash\":\"{EscapeJson(deviceIdHash)}\"," +
                   eventFields +
                   BuildVersionFields(abGroup, clockBad) +
                   $"\"ts\":{ts}" +
                   "}";
        }

        /// <summary><c>cp_iap_purchase_start</c>. Группа — из <paramref name="data"/>: null — текущая, "" — без группы.</summary>
        // Internal for EditMode tests.
        internal static string BuildIapPurchaseStartJson(
            IapPurchaseEventData data, string appId, string deviceIdHash, long ts, string eventId, bool isDebug,
            bool clockBad = false)
        {
            return BuildAppEventJson("cp_iap_purchase_start", eventId, appId, deviceIdHash,
                BuildIapPurchaseStartFields(data, isDebug), data.AbGroup, clockBad, ts);
        }

        /// <summary><c>cp_iap_purchase_result</c>. Группа — из <paramref name="data"/> (из журнала попыток).</summary>
        // Internal for EditMode tests.
        internal static string BuildIapPurchaseResultJson(
            IapPurchaseEventData data, string appId, string deviceIdHash, long ts, string eventId, bool isDebug,
            bool clockBad = false)
        {
            return BuildAppEventJson("cp_iap_purchase_result", eventId, appId, deviceIdHash,
                BuildIapPurchaseResultFields(data, isDebug), data.AbGroup, clockBad, ts);
        }

        // Internal for EditMode tests.
        internal static string BuildHubOpenJson(
            HubOpenEventData data, string appId, string deviceIdHash, long ts, string eventId, string abGroup = null)
        {
            return BuildAppEventJson("cp_hub_open", eventId, appId, deviceIdHash, BuildHubOpenFields(data), abGroup, false, ts);
        }

        // Internal for EditMode tests.
        internal static string BuildMiniGameEnterJson(
            MiniGamePlayEventData data, string appId, string deviceIdHash, long ts, string eventId)
        {
            return BuildAppEventJson("cp_minigame_enter", eventId, appId, deviceIdHash,
                BuildMiniGameEnterFields(data), data.AbGroup, false, ts);
        }

        // Internal for EditMode tests.
        internal static string BuildMiniGameExitJson(
            MiniGamePlayEventData data, string appId, string deviceIdHash, long ts, string eventId)
        {
            return BuildAppEventJson("cp_minigame_exit", eventId, appId, deviceIdHash,
                BuildMiniGameExitFields(data), data.AbGroup, false, ts);
        }

        private static string BuildAppstoreSdkModeField(string mode) =>
            $"\"appstore_sdk_mode\":\"{EscapeJson(string.IsNullOrEmpty(mode) ? UnknownAppstoreSdkMode : mode)}\",";

        private static string BuildIapPurchaseStartFields(IapPurchaseEventData data, bool isDebug)
        {
            return BuildStringField("click_id", data.ClickId) +
                   BuildStringField("sku", data.Sku) +
                   BuildStringField("minigame_id", data.MiniGameId) +
                   BuildStringField("placement", data.Placement) +
                   BuildStringField("creative_title", data.CreativeTitle) +
                   BuildStringField("donor_minigame", data.DonorMiniGame) +
                   BuildStringField("hub_source", data.HubSource) +
                   BuildStringField("hub_open_id", data.HubOpenId) +
                   BuildStringField("price_display", data.PriceDisplay) +
                   BuildPriceUsdField(data.PriceUsdSdk) +
                   BuildStringField("request_id", data.RequestId) +
                   BuildAppstoreSdkModeField(data.AppstoreSdkMode) +
                   BuildBoolField("is_debug", isDebug);
        }

        /// <summary>
        /// <c>amazon_user_id</c> пишется, только если он есть в данных: слать ли постоянный id
        /// аккаунта, решает вызывающий (только success_new и approved_later с чеком).
        /// </summary>
        private static string BuildIapPurchaseResultFields(IapPurchaseEventData data, bool isDebug)
        {
            return BuildStringField("result", data.Result) +
                   BuildStringField("delivery", data.Delivery) +
                   BuildStringField("matched_state", data.MatchedState) +
                   BuildStringField("sku", data.Sku) +
                   BuildStringField("minigame_id", data.MiniGameId) +
                   BuildStringField("click_id", data.ClickId) +
                   BuildStringField("receipt_id", data.ReceiptId) +
                   BuildPositiveLongField("purchase_date", data.PurchaseDateMs) +
                   BuildStringField("amazon_status", data.AmazonStatus) +
                   BuildStringField("reason", data.Reason) +
                   BuildStringField("amazon_user_id", data.AmazonUserId) +
                   BuildStringField("placement", data.Placement) +
                   BuildStringField("creative_title", data.CreativeTitle) +
                   BuildStringField("donor_minigame", data.DonorMiniGame) +
                   BuildStringField("hub_source", data.HubSource) +
                   BuildStringField("hub_open_id", data.HubOpenId) +
                   BuildStringField("price_display", data.PriceDisplay) +
                   BuildPriceUsdField(data.PriceUsdSdk) +
                   BuildPositiveLongField("attempt_ts", data.AttemptTsMs) +
                   BuildAppstoreSdkModeField(data.AppstoreSdkMode) +
                   BuildBoolField("is_debug", isDebug);
        }

        private static string BuildHubOpenFields(HubOpenEventData data)
        {
            return BuildStringField("hub_open_id", data.HubOpenId) +
                   BuildStringField("hub_source", data.HubSource) +
                   BuildStringField("minigame_id", data.MiniGameId) +
                   BuildStringField("click_id", data.ClickId) +
                   BuildIntField("owned_count", data.OwnedCount) +
                   BuildIntField("catalog_count", data.CatalogCount);
        }

        private static string BuildMiniGameEnterFields(MiniGamePlayEventData data)
        {
            return BuildStringField("minigame_id", data.MiniGameId) +
                   BuildStringField("play_id", data.PlayId) +
                   BuildBoolField("owned", data.Owned);
        }

        private static string BuildMiniGameExitFields(MiniGamePlayEventData data)
        {
            return BuildStringField("minigame_id", data.MiniGameId) +
                   BuildStringField("play_id", data.PlayId) +
                   BuildIntField("duration_s", data.DurationSeconds) +
                   BuildStringField("reason", data.Reason);
        }

        /// <summary>Пустой список — как "[]", а не пропуск поля (требование ТЗ).</summary>
        private static string BuildJsonStringArray(List<string> items)
        {
            if (items == null || items.Count == 0)
                return "[]";

            var sb = new StringBuilder(items.Count * 24 + 2);
            sb.Append('[');
            for (int i = 0; i < items.Count; i++)
            {
                if (i > 0)
                    sb.Append(',');
                sb.Append('"').Append(EscapeJson(items[i])).Append('"');
            }
            sb.Append(']');
            return sb.ToString();
        }

        /// <summary>Отсутствующее строковое поле — голое null, а не пустая строка (требование ТЗ).</summary>
        private static string JsonStringOrNull(string s) =>
            string.IsNullOrEmpty(s) ? "null" : "\"" + EscapeJson(s) + "\"";

        /// <summary>Канонический хеш связки: receiptIds уже отсортированы вызывающим.</summary>
        private static string ComputeIapLinkHash(string deviceIdHash, string amazonUserId, List<string> receiptIds)
        {
            var sb = new StringBuilder(deviceIdHash.Length + amazonUserId.Length + receiptIds.Count * 24 + 2);
            sb.Append(deviceIdHash).Append('|').Append(amazonUserId).Append('|');
            for (int i = 0; i < receiptIds.Count; i++)
            {
                if (i > 0)
                    sb.Append(',');
                sb.Append(receiptIds[i]);
            }

            using (var sha256 = SHA256.Create())
            {
                byte[] hash = sha256.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }

        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            var sb = new StringBuilder(s.Length + 2);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"':  sb.Append("\\\""); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.AppendFormat("\\u{0:X4}", (int)c);
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        /// <summary>Формат буфера незакрытых баннерных пачек в PlayerPrefs (<see cref="BannerBatchesKey"/>).</summary>
        [Serializable]
        private class BannerBatchState
        {
            public List<BannerImpressionBatch> Items = new();
        }
    }
}
#endif
