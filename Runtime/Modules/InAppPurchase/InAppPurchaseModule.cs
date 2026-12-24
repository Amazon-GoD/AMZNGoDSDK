#if AMZN_IAP_ENABLED
using System;
using System.Collections.Generic;
using com.amazon.device.iap.cpt;
using UnityEngine;

namespace AMZNGoDSDK.Runtime
{
    /// <summary>
    /// Amazon Appstore IAP (ТЗ «исправление IAP», ред. 3).
    ///
    /// Источник истины о правах — чеки Amazon: подписка/разовая покупка активна, если в
    /// ПОЛНОМ ответе GetPurchaseUpdates есть её чек с пустым CancelDate. Результат сверки
    /// применяется снапшотом целиком; любой сбой оставляет состояние Unknown, а не «прав
    /// нет». SDK ничего не начисляет (IAP-13): он сообщает состояние
    /// (Unknown/Entitled/NotEntitled), события выдачи и снятия прав и начало новых
    /// оплаченных периодов подписки — начисляет игра.
    ///
    /// Оркестрация здесь; механика — в Core/: каталог продуктов, журналы чеков, стор прав,
    /// сессия сверки, калькулятор периодов, повторы с бэкоффом, шов к плагину Amazon и
    /// аналитика. Плагин Amazon (Plugins/Amazon/AmazonIapV2) не тронут.
    /// </summary>
    public class InAppPurchaseModule : ModuleBase
    {
        // Amazon GetProductData принимает не больше 100 SKU за запрос.
        private const int ProductDataBatchSize = 100;

        // IAP-11: пересверка на возврате из фона, если состояние старше этого.
        private const float ReconcileStaleSeconds = 5f * 60f;

        // IAP-21: окно блокировки повторной покупки. Ответ может не прийти вовсе (игрок
        // свернул приложение на диалоге, мост умер) — бессрочный лок заблокировал бы
        // магазин до перезапуска.
        private const float PendingPurchaseWindowSeconds = 90f;

        private InAppPurchaseSettingData settings;

        private IIapServiceGateway _gateway;
        private bool _serviceReady;

        private readonly IapProductCatalog _catalog = new();
        private readonly IapReceiptJournal _journal = new();
        private readonly IapEntitlementStore _entitlements = new();
        private readonly IapAnalytics _analytics = new();

        // Хаб мини-игр (разовые покупки с MiniGameId): журнал попыток на диске, исходы
        // покупок и таймер «ответ не пришёл». Обычные товары этот код не задевает.
        private readonly IapAttemptJournal _attempts = new();
        private readonly IapNoResponseTimer _noResponse = new();
        private IapHubPurchaseTracker _hub;
        private string _appstoreSdkMode = "unknown";

        // Сколько ждём ответа VerifyLicense, прежде чем взять режим как есть.
        private const float LicenseResponseTimeoutSeconds = 10f;
        private readonly AppstoreLicenseCheck _licenseCheck = new AppstoreLicenseCheck(LicenseResponseTimeoutSeconds);
        private bool _reconciledOnceLoaded;
        private bool _reconciledOnce;
        private float _lastOpenAttemptsReconcileRealtime = float.NegativeInfinity;

        // Набор открытых (E/G) мини-игр на момент последнего оповещения; null — в этой
        // сессии оповещения ещё не было (первое — после первой сверки).
        private HashSet<string> _ownedMiniGames;

        private readonly List<Action<IapPurchaseOutcome>> _purchaseResultListeners = new();
        private readonly List<Action> _miniGamesOwnedChangedListeners = new();

        // Отладочные покупки (редактор и debug-сборки): SKU, по которым открыт диалог.
        private readonly HashSet<string> _debugInFlight = new();
        private static InAppPurchaseModule _instance;

        private IapRetryScheduler _reconcileRetry;
        private IapRetryScheduler _catalogRetry;

        // Текущий прогон сверки; null — сверка не идёт. Обрыв = выбросить сессию целиком,
        // частичный ответ не применяется никогда.
        private IapReconcileSession _reconcileSession;
        private readonly List<Action<bool>> _restoreCallbacks = new();
        private float _lastReconcileRealtime = float.NegativeInfinity;

        // Чеки последней успешной сверки: доначисление периодов, когда доверенное время
        // приходит ПОЗЖЕ ответа Amazon (старт без сети).
        private IReadOnlyList<PurchaseReceipt> _lastReceipts;

        // App User ID Amazon-покупателя из последнего ответа стора (ТЗ «связка покупок и
        // источника трафика»): читается из обоих колбэков, уходит в iap_link по завершении
        // полной сверки — там же, где доступен список чеков всех страниц.
        private string _amazonUserId;

        // IAP-21: SKU текущей покупки + отметка времени + защёлка «терминальное событие
        // воронки уже отправлено» (ветка catch шлёт failed, но нативка после этого всё ещё
        // может прислать ответ — иначе на один started пришлись бы и failed, и success).
        private string _pendingPurchaseSku;
        private string _pendingPurchaseRequestId;
        private float _pendingPurchaseStartedRealtime;
        private bool _pendingTerminalReported;

        public Action<string> OnPurchaseComplete;
        public Action<string> OnPurchaseFailedCallback;

        private readonly List<Action<IapEntitlement>> _grantedListeners = new();
        private readonly List<Action<IapEntitlement>> _revokedListeners = new();
        private readonly List<Action<IapPeriodStarted>> _periodListeners = new();

        /// <summary>Сервис поднят и каталог запрошен: BuyProduct легален. Состоянию прав
        /// верить рано — см. <see cref="IsRestored"/> (IAP-11).</summary>
        public bool IsInitialized { get; private set; }

        /// <summary>Была успешная ПОЛНАЯ сверка с Amazon в этой сессии — состоянию можно верить.</summary>
        public bool IsRestored => _entitlements.ReconciledThisSession;

        public DateTime LastReconciliationUtc => _entitlements.ReconciledAtUtc;

        public void Construct(InAppPurchaseSettingData iapSettings)
        {
            settings = iapSettings;
            Enabled = iapSettings.Enabled;
            _instance = this;
        }

        #region Initialization

        public override void Initialize()
        {
            if (!Enabled)
                return;

            _reconcileRetry?.Cancel();
            _catalogRetry?.Cancel();
            _reconcileRetry = new IapRetryScheduler(this, RetryReconcile, OnReconcileExhausted, OnReconcileRunFailed);
            _catalogRetry = new IapRetryScheduler(this, RetryCatalog, null);

            _catalog.Configure(settings);

            // Миграция строго до первого обращения к Amazon: засев GrantedReceipts из
            // старого журнала — иначе вся история расходуемых выдастся повторно (IAP-12).
            IapReceiptJournal.MigrateIfNeeded(_catalog.LongLivedSkus);
            _journal.Load();
            _entitlements.Load();
            _attempts.Load();
            PurgeExpiredAttempts();   // без доверенного времени — no-op, повтор в OnTrustedTimeAvailable

            // Грейс на старте НЕ проверяется (IAP-32): до первой сверки отметка старая по
            // определению, и вернувшийся через неделю игрок с сетью получал бы мигание
            // «прав нет» → «права есть» плюс ложный отзыв в аналитике. Грейс оценивается
            // после реального провала сверки (OnReconcileExhausted) и на форграунде.
            SdkTrustedTime.OnFirstFreshTime += OnTrustedTimeAvailable;
            StartCoroutine(SdkTrustedTime.FetchOnce());

            InitializeAmazonIAP();
        }

        private void InitializeAmazonIAP()
        {
            if (!_serviceReady)
            {
                _gateway ??= new AmazonIapV2Gateway();

                if (!_gateway.TryAcquire(OnGetProductDataResponse, OnPurchaseResponseHandler,
                        OnGetPurchaseUpdatesResponse, out var error))
                {
                    Debug.LogError($"[AMZNGoDSDK] Amazon IAP service init error: {error}");
                    _analytics.CatalogFailed("init_error");
                    return;
                }

                _serviceReady = true;

                // Запасное значение: до ответа VerifyLicense здесь придёт UNKNOWN.
                ReadAppstoreSdkMode();
                StartLicenseCheck();
            }

            // Идемпотентно: список запроса каталога наполняется заново при каждом вызове,
            // поэтому RetryInitialize реально перезапрашивает цены (IAP-04).
            _catalog.Configure(settings);
            RequestProductData();
            StartReconcile(null);
            RetryPendingFulfillments();

            if (!IsInitialized)
            {
                IsInitialized = true;
                Debug.Log("[AMZNGoDSDK] Amazon IAP initialized");
            }
        }

        /// <summary>
        /// Повтор инициализации/каталога после сбоя. Дёргается автоматически повторами с
        /// бэкоффом и доступен игре через AmznGoDSDKCore (IAP-04: раньше не вызывался
        /// нигде и не работал бы из-за пустого списка SKU при повторном вызове).
        /// </summary>
        public void RetryInitialize()
        {
            if (!Enabled)
                return;

            InitializeAmazonIAP();
        }

        /// <summary>Автоповтор ТОЛЬКО каталога: полный InitializeAmazonIAP при каждой
        /// неудачной волне заодно гонял бы сверку и NotifyFulfillment в сторону Amazon.</summary>
        private void RetryCatalog()
        {
            if (!_serviceReady)
            {
                InitializeAmazonIAP();
                return;
            }

            _catalog.Configure(settings);
            RequestProductData();
        }

        private void RequestProductData()
        {
            var skus = _catalog.CatalogRequestSkus;
            if (skus.Count == 0)
                return;

            // Батчи по 100: один сверхлимитный запрос падает целиком вместе со всем каталогом.
            for (int i = 0; i < skus.Count; i += ProductDataBatchSize)
            {
                var batch = new List<string>();
                int end = Math.Min(i + ProductDataBatchSize, skus.Count);
                for (int j = i; j < end; j++)
                    batch.Add(skus[j]);

                if (!_gateway.TryGetProductData(batch, out var error))
                {
                    Debug.LogError($"[AMZNGoDSDK] GetProductData batch [{i}..{end}) failed: {error}");
                    _analytics.CatalogFailed("catalog_request_failed");
                    _catalogRetry.OnFailure();
                    return;
                }
            }
        }

        private void OnGetProductDataResponse(GetProductDataResponse response)
        {
            if (response.Status != "SUCCESSFUL")
            {
                Debug.LogWarning($"[AMZNGoDSDK] GetProductData failed: {response.Status}");
                _analytics.CatalogFailed("catalog_response_failed", response.Status);
                _catalogRetry.OnFailure();
                return;
            }

            _catalogRetry.OnSuccess();

            if (response.ProductDataMap != null)
                _catalog.StoreProductData(response.ProductDataMap);

            if (response.UnavailableSkus != null && response.UnavailableSkus.Count > 0)
            {
                // Приходит ВНУТРИ SUCCESSFUL — частичная недоступность части SKU, а не
                // отказ запроса каталога. Отдельная причина уровня 1.
                Debug.LogWarning($"[AMZNGoDSDK] Unavailable SKUs: {string.Join(", ", response.UnavailableSkus)}");
                _analytics.CatalogFailed("sku_unavailable");
            }

            Debug.Log($"[AMZNGoDSDK] Product data loaded: {_catalog.CachedProductCount} products");
        }

        #endregion

        #region Purchase

        public void BuyProduct(string productId) => BuyProduct(productId, null);

        /// <summary>
        /// Покупка с контекстом мини-игры хаба (тап по креативу или UNLOCK в хабе). ctx == null —
        /// обычная покупка игры, поведение прежнее. С контекстом каждая попытка первым шагом
        /// пишется в журнал на диск, а любой её исход, включая локальную блокировку, приходит
        /// слушателям <see cref="AddPurchaseResultListener"/> и в cp_iap_purchase_result.
        /// </summary>
        public void BuyProduct(string productId, IapPurchaseContext ctx)
        {
            productId ??= "unknown";                     // единая нормализация ключа SKU в воронке

            _analytics.PurchaseRequested(productId);     // ПЕРВОЙ строкой — каждое нажатие (IAP-29)

            // Запись clicked — до локальных проверок и сразу на диск: приложение могут убить
            // на диалоге Amazon, а источник покупки потеряться не должен.
            IapAttemptRecord attempt = ctx != null ? BeginHubAttempt(productId, ctx) : null;

            // Подписки выключены параметром Remote Config, в том числе мини-игры, проданные подпиской.
            // Разовые и расходуемые покупки, а также права уже оформленных подписок это не затрагивает.
            // В отличие от остальных blocked, игра получает failed: отказ штатный, и экран «покупка…»
            // должен закрыться. Покупке из хаба ответ приносит HubBlocked.
            if (SdkMonetization.IsDisabled && IsSubscriptionProduct(productId))
            {
                Debug.LogWarning($"[AMZNGoDSDK] Subscriptions are switched off by Remote Config, rejecting {productId}");
                _analytics.PurchaseBlocked(productId, "monetization_disabled");
                if (attempt != null)
                    HubBlocked(attempt, "monetization_disabled");
                else
                    SafeInvokePurchaseFailed(productId);
                return;
            }

            if (attempt != null && DebugPurchasesActive && IsMiniGameSku(productId))
            {
                BuyProductDebug(productId, attempt);
                return;
            }

            // IAP-29: линия раздела — ушёл вызов в Amazon или нет. Локальные отказы — в
            // blocked, started шлётся только после успешного TryPurchase: инварианты
            // requested = started + blocked и started = success + failed.
            if (!_serviceReady)
            {
                Debug.LogError("[AMZNGoDSDK] Store not initialized. Purchase impossible.");
                _analytics.PurchaseBlocked(productId, "not_initialized");
                HubBlocked(attempt, "not_initialized");
                return;
            }

            if (!_catalog.CanBuy(productId))
            {
                Debug.LogError($"[AMZNGoDSDK] Product not registered or disabled: {productId}");
                _analytics.PurchaseBlocked(productId, "product_not_registered");
                HubBlocked(attempt, "product_not_registered");
                return;
            }

            // IAP-21: вторая покупка до ответа перетёрла бы SKU текущей, и отказ по первой
            // приписался бы второму товару. Лок только внутри окна — см. константу.
            if (_pendingPurchaseSku != null
                && Time.realtimeSinceStartup - _pendingPurchaseStartedRealtime < PendingPurchaseWindowSeconds)
            {
                Debug.LogWarning($"[AMZNGoDSDK] Purchase already in progress ({_pendingPurchaseSku}), rejecting {productId}");
                _analytics.PurchaseBlocked(productId, "purchase_in_progress");
                HubBlocked(attempt, "purchase_in_progress");   // закрывается только своя запись
                return;
            }

            _pendingPurchaseSku = productId;
            _pendingPurchaseStartedRealtime = Time.realtimeSinceStartup;
            _pendingTerminalReported = false;

            if (!_gateway.TryPurchase(productId, out var requestId, out var error))
            {
                // Текст ошибки в событие не кладём: там урлы/id аккаунта — рост
                // кардинальности параметра и утечка PII. Вызов в Amazon не ушёл → blocked;
                // started не отправлен, поэтому защёлка глушит терминал позднего ответа
                // нативки целиком (терминал без started сломал бы инвариант).
                Debug.LogError($"[AMZNGoDSDK] Purchase threw for {productId}: {error}");
                _analytics.PurchaseBlocked(productId, "exception");
                _pendingTerminalReported = true;
                _pendingPurchaseSku = null;
                _pendingPurchaseRequestId = null;
                HubBlocked(attempt, "exception");
                return;
            }

            // Ответ приходит асинхронно (UnitySendMessage, не раньше следующего кадра),
            // поэтому записать RequestId и отправить started после вызова — безопасно.
            _pendingPurchaseRequestId = requestId;

            // Журнал started + request_id (ключ сопоставления с ответом) → cp_iap_purchase_start
            // → таймер no_response.
            HubStarted(attempt, requestId, startNoResponseTimer: true);

            _analytics.PurchaseStarted(productId);       // вызов реально ушёл в Amazon (IAP-29)
        }

        private void OnPurchaseResponseHandler(PurchaseResponse response)
        {
            // Покупатель один на устройство — читаем из любого ответа, включая чужие/FAILED
            // (AmazonUserData приходит и там). AmazonUserData — обычный C#-класс, ?. безопасен.
            if (!string.IsNullOrEmpty(response.AmazonUserData?.UserId))
                _amazonUserId = response.AmazonUserData.UserId;

            // Ответ ЧУЖОГО запроса (RequestId есть с обеих сторон и не совпал) — например,
            // покупка, брошенная на диалоге дольше 90-секундного окна, чей ответ пришёл уже
            // после старта следующей. Чек из него обрабатываем честно (деньги могли
            // списаться), но лок и воронку ТЕКУЩЕЙ покупки не трогаем: раньше такой ответ
            // закрывал текущую покупку и приписывал ей чужой отказ. Когда сравнивать нечего
            // (editor-стаб/симулятор без RequestId) — считаем ответ своим, как раньше.
            bool foreign = _pendingPurchaseSku != null
                && !string.IsNullOrEmpty(response.RequestId)
                && !string.IsNullOrEmpty(_pendingPurchaseRequestId)
                && response.RequestId != _pendingPurchaseRequestId;

            string pendingSku;
            bool terminalAlreadySent;

            if (foreign)
            {
                Debug.LogWarning($"[AMZNGoDSDK] Purchase response for a stale request {response.RequestId} " +
                                 $"(current: {_pendingPurchaseRequestId}) — processing receipt without touching the current purchase");
                pendingSku = null;   // атрибуция только по чеку, не по текущей покупке

                // Терминал воронки ЧУЖОЙ покупки шлём: её started уже отправлен, и закрыть
                // его, кроме как отсюда, нечем — глушение ломало бы started ≈ success +
                // failed ровно на мультитапах. SKU берётся из чека — отдельный ключ воронки,
                // с текущей покупкой не конфликтует. Ответ без чека (типичный FAILED) закрыть
                // нечем: SKU неизвестен, терминал под "unknown" загрязнил бы воронку —
                // подавляем. Состояние ТЕКУЩЕЙ покупки не трогаем в любом случае.
                terminalAlreadySent = string.IsNullOrEmpty(response.PurchaseReceipt?.Sku);
            }
            else
            {
                pendingSku = _pendingPurchaseSku;
                terminalAlreadySent = _pendingTerminalReported;
                _pendingPurchaseSku = null;      // обнуляем ДО внешних колбэков (ре-энтрантный BuyProduct)
                _pendingPurchaseRequestId = null;
                _pendingTerminalReported = false;
            }

            // ALREADY_ENTITLED (Appstore SDK 3.0.9) для разовой покупки значит то же «уже
            // куплено», что ALREADY_PURCHASED: без этого он уходил без чека как no_receipt, а
            // с чеком — как новая продажа.
            bool alreadyStatus = response.Status == "ALREADY_PURCHASED" || response.Status == "ALREADY_ENTITLED";
            bool successStatus = response.Status == "SUCCESSFUL" || alreadyStatus;

            // Запись журнала попыток этого ответа (покупка мини-игры хаба) или null.
            IapAttemptRecord hubAttempt = FindHubAttempt(response, pendingSku, foreign);

            if (successStatus)
            {
                var receipt = response.PurchaseReceipt;
                if (receipt == null)
                {
                    string noReceiptSku = pendingSku ?? "unknown";

                    if (alreadyStatus)
                    {
                        // Повторное нажатие «купить»: ALREADY_PURCHASED часто приходит БЕЗ
                        // чека. Это не отказ и не продажа — в воронке already_owned (IAP-16),
                        // право подтвердит сверка. Игре — failed: ничего не выдано.
                        Debug.Log($"[AMZNGoDSDK] Purchase {response.Status} without receipt: {noReceiptSku}");
                        if (!terminalAlreadySent)
                            _analytics.PurchaseSuccess(noReceiptSku, alreadyOwned: true);
                        HubLiveWithoutReceipt(hubAttempt, response.Status);   // already_owned без чека
                        StartReconcile(null);
                        if (!foreign)
                            SafeInvokePurchaseFailed(noReceiptSku);
                        return;
                    }

                    // SUCCESSFUL, а чека нет — деньги могли списаться. Чек почти наверняка
                    // приедет в истории: перезапрашиваем её прямо здесь (IAP-20).
                    Debug.LogWarning($"[AMZNGoDSDK] Purchase {response.Status} without receipt: {noReceiptSku}");
                    if (!terminalAlreadySent)
                        _analytics.PurchaseFailed(noReceiptSku, "no_receipt");
                    HubLiveWithoutReceipt(hubAttempt, response.Status);   // error/no_receipt → awaiting_receipt
                    StartReconcile(null);
                    if (!foreign)
                        SafeInvokePurchaseFailed(noReceiptSku);
                    return;
                }

                string sku = string.IsNullOrEmpty(receipt.Sku) ? (pendingSku ?? "unknown") : receipt.Sku;
                bool alreadyOwned = alreadyStatus;

                Debug.Log($"[AMZNGoDSDK] Purchase {response.Status}: {sku}");

                // Исключение из обработки (журнал, PlayerPrefs) не должно всплыть в FireEvent
                // плагина и оставить игру без терминального колбэка — класс проблемы IAP-01.
                LiveReceiptOutcome outcome;
                try
                {
                    outcome = ProcessLiveReceipt(receipt, newPurchase: !alreadyOwned);
                    _journal.SaveIfDirty();
                }
                catch (Exception e)
                {
                    Debug.LogError($"[AMZNGoDSDK] Live receipt processing threw for {sku}: {e}");
                    if (!terminalAlreadySent)
                        _analytics.PurchaseFailed(sku, "exception");
                    HubLiveError(hubAttempt, response.Status, "exception");
                    StartReconcile(null);   // чек не подтверждён — вернётся в истории
                    if (!foreign)
                        SafeInvokePurchaseFailed(sku);
                    return;
                }

                // Фолбэк-матчинг мог нормализовать receipt.Sku (term → родительский):
                // колбэки и воронка должны нести SKU, который игра знает по настройкам.
                if (!string.IsNullOrEmpty(receipt.Sku))
                    sku = receipt.Sku;

                if (outcome == LiveReceiptOutcome.NotProcessed)
                {
                    // Стор ответил SUCCESSFUL, но выдать нечего (SKU не настроен, тип
                    // разошёлся): игре — честный failed, а не вечное молчание с подвисшим
                    // UI покупки. Чек не закрыт и вернётся сверкой, когда конфиг починят.
                    if (!terminalAlreadySent)
                        _analytics.PurchaseFailed(sku, "receipt_not_processed");
                    HubLiveError(hubAttempt, response.Status, "receipt_not_processed");
                    StartReconcile(null);
                    if (!foreign)
                        SafeInvokePurchaseFailed(sku);
                    return;
                }

                // Аналитика ПОСЛЕ выдачи (IAP-01) и с разрезом new/already_owned (IAP-16):
                // повторная покупка того, чем игрок уже владеет, — не продажа.
                if (!terminalAlreadySent)
                    _analytics.PurchaseSuccess(sku, alreadyOwned);

                // Мини-игра хаба: success_new / already_owned (и случай ALREADY_* с чеком
                // чужой попытки), затем «набор открытых изменился».
                HubLiveReceipt(hubAttempt, sku, response, receipt);
                RefreshOwnedMiniGames(establish: false);

                // Duplicate — повторный чек уже выданного расходуемого (дублированный ответ
                // нативки): терминальный колбэк по нему уже был, второй OnPurchaseComplete
                // начислил бы товар дважды («ровно один раз на чек», README §3).
                if (outcome == LiveReceiptOutcome.Granted)
                    SafeInvokePurchaseComplete(sku);

                // Живая покупка применила только-добавляющее обновление; полная сверка
                // следом подтверждает его штатным снапшотом.
                StartReconcile(null);
            }
            else
            {
                string sku = response.PurchaseReceipt?.Sku ?? pendingSku ?? "unknown";
                Debug.LogWarning($"[AMZNGoDSDK] Purchase failed: {sku} - {response.Status}");
                if (!terminalAlreadySent)
                    _analytics.PurchaseFailed(sku, IapAnalytics.MapAmazonStatus(response.Status));

                // PENDING → pending (ждём родителя), FAILED → failed_or_cancelled, прочее — по статусу.
                HubLiveWithoutReceipt(hubAttempt, response.Status);

                if (!foreign)
                    SafeInvokePurchaseFailed(sku);
            }
        }

        private enum LiveReceiptOutcome
        {
            /// <summary>Чек дал новое право/товар — игре положен OnPurchaseComplete.</summary>
            Granted,

            /// <summary>Повторный чек уже выданного (дублированный ответ нативки):
            /// терминал по нему уже был, колбэки не зовутся.</summary>
            Duplicate,

            /// <summary>Чек не обработан (пустые поля, ненастроенный SKU, расхождение
            /// типа) — игре положен failed, чек не закрыт и вернётся сверкой.</summary>
            NotProcessed,
        }

        /// <summary>
        /// Чек живой покупки. Только добавление: свежий SUCCESSFUL-чек может дать право или
        /// товар, но никогда ничего не снимает — снятие исключительно снапшотом сверки.
        /// Матчинг к настройкам — с нормализацией term SKU (раздел H ТЗ).
        /// newPurchase = статус SUCCESSFUL (не ALREADY_PURCHASED): только такой чек — новая
        /// транзакция, которой положен якорь журнала периодов.
        /// </summary>
        private LiveReceiptOutcome ProcessLiveReceipt(PurchaseReceipt receipt, bool newPurchase)
        {
            if (string.IsNullOrEmpty(receipt.ReceiptId) || string.IsNullOrEmpty(receipt.Sku))
                return LiveReceiptOutcome.NotProcessed;

            if (!TryResolveAndNormalize(receipt, out var product))
            {
                LogUnknownReceipt(receipt);
                return LiveReceiptOutcome.NotProcessed;
            }

            if (!ValidateProductType(receipt, product))
                return LiveReceiptOutcome.NotProcessed;

            _entitlements.MarkEverPurchased(receipt.Sku);
            var outcome = LiveReceiptOutcome.Granted;

            switch (product.Kind)
            {
                case IapProductKind.Consumable:
                    // Идемпотентность по ReceiptId — ранний return старого кода, который
                    // гасил переоценку подписок (IAP-02), переехал ровно сюда. Повторный
                    // чек (дублированный ответ нативки) не даёт второго начисления.
                    if (_journal.IsGranted(receipt.ReceiptId))
                        outcome = LiveReceiptOutcome.Duplicate;
                    _journal.MarkGranted(receipt.ReceiptId);
                    break;

                case IapProductKind.Subscription:
                    _entitlements.ApplyLivePurchaseGrant(receipt.Sku, receipt.ReceiptId);
                    RaiseGranted(receipt.Sku);

                    // Якорь журнала для СВЕЖЕЙ покупки: без него FirePeriods, вышедший по
                    // отсутствию доверенного времени, оставил бы чек неизвестным журналу — и
                    // первое время спустя N периодов выдало бы только текущий (правило
                    // засева), молча съев промежуточные. -1 = «чек знаем, не выдано ни
                    // одного» → позже выдастся диапазон с нуля. Восстановленным чекам якорь
                    // НЕ ставится: переустановка + недоступный бэкенд получили бы всю
                    // историю подписки (фарм, от которого правило засева и защищает).
                    if (newPurchase && !_journal.TryGetLastFiredPeriod(receipt.ReceiptId, out _))
                        _journal.SetLastFiredPeriod(receipt.ReceiptId, -1);

                    FirePeriods(receipt, product);   // журнал пишут ОБЕ ветки через один хелпер (IAP-14)
                    break;

                case IapProductKind.NonConsumable:
                    _entitlements.ApplyLivePurchaseGrant(receipt.Sku, receipt.ReceiptId);
                    RaiseGranted(receipt.Sku);
                    break;
            }

            NotifyFulfillmentSafe(receipt.ReceiptId);
            return outcome;
        }

        #endregion

        #region Reconcile (GetPurchaseUpdates)

        public void RestorePurchases(Action<bool> onComplete = null)
        {
            if (!_serviceReady)
            {
                Debug.LogWarning("[AMZNGoDSDK] Cannot restore purchases — not initialized");
                onComplete?.Invoke(false);
                return;
            }

            StartReconcile(onComplete);
        }

        /// <summary>Ручная пересверка прав; ею же пользуются форграунд и повторы.</summary>
        public void RefreshEntitlements()
        {
            if (_serviceReady)
                StartReconcile(null);
        }

        private void StartReconcile(Action<bool> onComplete)
        {
            // TryBegin can expire the previous run and fail its waiting callbacks.
            // Register the new caller only afterwards, so it belongs to the new/current run.
            bool started = _reconcileRetry.TryBegin();
            if (onComplete != null)
                _restoreCallbacks.Add(onComplete);

            // Single-flight: один прогон собирает все страницы; поздние ответы старых
            // прогонов фильтруются по RequestId. Колбэк дождётся текущего прогона.
            if (!started)
                return;

            BeginReconcileRun();
        }

        private void RetryReconcile()
        {
            if (_serviceReady && _reconcileRetry.TryBegin())
                BeginReconcileRun();
        }

        private void BeginReconcileRun()
        {
            // Новый прогон всегда с Reset=true и чистых аккумуляторов — дожимать оборванную
            // цепочку нельзя (IAP-03): Reset=false отдаёт только новое, а для подписок лишь
            // неподтверждённое.
            _reconcileSession = new IapReconcileSession();

            if (!_gateway.TryGetPurchaseUpdates(true, out var requestId, out var error))
            {
                Debug.LogError($"[AMZNGoDSDK] GetPurchaseUpdates failed: {error}");
                OnReconcileRunFailed();
                return;
            }

            _reconcileSession.RegisterRequest(requestId);
        }

        private void OnReconcileRunFailed()
        {
            // Exhaustion can raise game callbacks that start another Restore. Detach
            // this run's callers before invoking anything outside the scheduler.
            var callbacks = TakeRestoreCallbacks();
            _reconcileSession = null;    // частичный ответ выбрасывается целиком
            try
            {
                _reconcileRetry.OnFailure(); // бэкофф 2/8/30 с; состояние остаётся Unknown
            }
            finally
            {
                // Ручной Restore завершается по первому сбою; ретраи идут фоном.
                CompleteRestoreCallbacks(callbacks, false);
            }
        }

        private void OnReconcileExhausted()
        {
            // Попытки кончились: по одной неудаче права НЕ трогаем (Unknown — не «прав
            // нет»), но именно здесь честное место грейса (IAP-32): «пытались проверить и
            // не смогли» — если сверки нет дольше порога, доступ снимается один раз.
            ApplyGrace();
        }

        /// <summary>
        /// Грейс: сверки нет дольше порога — доступ по сохранённому праву снимается. Мини-игра
        /// по подписке при этом закрывается, поэтому набор открытых мини-игр пересчитывается.
        /// </summary>
        private void ApplyGrace()
        {
            bool any = false;

            foreach (var sku in _entitlements.EvaluateGrace(DateTime.UtcNow, TermDaysFor))
            {
                any = true;
                _analytics.AccessRevoked(sku, "grace_expired");
                RaiseRevoked(sku);
            }

            if (any)
                RefreshOwnedMiniGames(establish: true);
        }

        private void OnGetPurchaseUpdatesResponse(GetPurchaseUpdatesResponse response)
        {
            // Native callbacks can arrive while the host is inactive and its watchdog
            // coroutine is stopped. Apply the same absolute deadline before any receipt.
            _reconcileRetry.ExpireIfNeeded();
            if (_reconcileSession == null)
            {
                Debug.LogWarning("[AMZNGoDSDK] GetPurchaseUpdates response without an active run — ignored");
                return;
            }

            // Ответ мёртвого прогона (ватчдог объявил его умершим, начался новый): страница
            // ЧУЖОЙ цепочки в текущей сессии — это неполный снапшот и массовое снятие прав.
            if (!_reconcileSession.OwnsResponse(response.RequestId))
            {
                Debug.LogWarning($"[AMZNGoDSDK] GetPurchaseUpdates response for a stale run ({response.RequestId}) — ignored");
                return;
            }

            if (response.Status != "SUCCESSFUL")
            {
                Debug.LogWarning($"[AMZNGoDSDK] GetPurchaseUpdates failed: {response.Status}");
                OnReconcileRunFailed();
                return;
            }

            // После проверок принадлежности прогону и статуса: из ответов мёртвых прогонов
            // и отказов ничего не читаем (тот же принцип, что для чеков).
            if (!string.IsNullOrEmpty(response.AmazonUserData?.UserId))
                _amazonUserId = response.AmazonUserData.UserId;

            // Нормализация ДО аккумуляции: снапшот прав считается по receipt.Sku, и term SKU
            // подписки должен быть приведён к настроенному родительскому уже здесь.
            if (response.Receipts != null)
                foreach (var receipt in response.Receipts)
                    TryResolveAndNormalize(receipt, out _);

            _reconcileSession.AddPage(response.Receipts);

            if (response.HasMore)
            {
                // Продолжение страниц внутри одного ответа — единственное место для Reset=false.
                if (!_gateway.TryGetPurchaseUpdates(false, out var requestId, out var error))
                {
                    Debug.LogError($"[AMZNGoDSDK] GetPurchaseUpdates continuation failed: {error}");
                    OnReconcileRunFailed();
                    return;
                }

                _reconcileSession.RegisterRequest(requestId);
                return;
            }

            var result = _reconcileSession.Complete(_catalog.LongLivedSkus);
            _reconcileSession = null;
            // No response is missing now. A Restore from a game callback must join
            // this application of the result even if the old deadline passes meanwhile.
            _reconcileRetry.FinishWaitingForResponse();
            try
            {
                ApplyReconcileResult(result);
            }
            catch (Exception e)
            {
                Debug.LogError($"[AMZNGoDSDK] Applying reconciliation failed: {e}");
                OnReconcileRunFailed();
            }
        }

        private void ApplyReconcileResult(IapReconcileResult result)
        {
            // 1. Чеки: выдача расходуемых (однократно), периоды подписок, подтверждения.
            //    Упавший NotifyFulfillment кладёт чек в очередь и НЕ рвёт цикл (IAP-03).
            //    try/catch на каждый чек: исключение (из игрового колбэка в том числе) не
            //    должно оставить снапшот неприменённым, а single-flight — залипшим.
            foreach (var receipt in result.Receipts)
            {
                try { ProcessRestoredReceipt(receipt); }
                catch (Exception e) { Debug.LogError($"[AMZNGoDSDK] Restored receipt {receipt.ReceiptId} processing threw: {e}"); }
            }

            // 2. Права — снапшотом целиком: единственное место, где право может стать NotEntitled.
            var diff = _entitlements.ApplySnapshot(result, _catalog.LongLivedSkus, DateTime.UtcNow);

            // Полная сверка применена: на этой установке известно, чем игрок владеет.
            MarkReconciledOnce();

            _lastReceipts = result.Receipts;
            _lastReconcileRealtime = Time.realtimeSinceStartup;
            _journal.SaveIfDirty();

            // Событие выдачи — сигнал состояния «игрок этим владеет», приходит при каждом
            // запуске (история приезжает целиком каждый раз). Обработчик игры обязан быть
            // идемпотентным и не начислять валюту — см. README.
            foreach (var sku in diff.Entitled)
                RaiseGranted(sku);

            foreach (var (sku, cause) in diff.Revoked)
            {
                // Причина для iap_access_revoked (IAP-31): чек с датой отмены у подписки —
                // истечение, у разовой покупки — возврат денег; исчезнувший чек — отдельный
                // сигнал (гонка класса IAP-26 или сбой истории), не отток.
                string reason = cause == IapSnapshotRevokeCause.ReceiptCancelled
                    ? (_catalog.TryResolve(sku, out var product) && product.Kind == IapProductKind.Subscription
                        ? "expired"
                        : "refunded")
                    : "receipt_gone";

                Debug.LogWarning($"[AMZNGoDSDK] Entitlement revoked by reconciliation: {sku} ({reason})");
                _analytics.AccessRevoked(sku, reason);
                RaiseRevoked(sku);
            }

            // Хаб мини-игр: чеки → результаты покупок (попытка, убитая на диалоге; одобрение
            // родителя; restored), затем «набор открытых изменился».
            ReportHubReconcileReceipts(result);
            RefreshOwnedMiniGames(establish: true);

            _reconcileRetry.OnSuccess();
            CompleteRestoreCallbacks(true);

            Debug.Log($"[AMZNGoDSDK] Reconciled with Amazon: receipts={result.Receipts.Count}, active=[{string.Join(", ", result.ActiveSkus)}]");

            // Связка device ↔ Amazon-покупатель — последним шагом: result.Receipts содержит
            // чеки ВСЕХ страниц полного прогона, живая покупка сюда тоже приводит (каждая её
            // ветка зовёт StartReconcile). Идемпотентность — на стороне AnalyticsModule.
            ReportIapLink(result);
        }

        /// <summary>
        /// Отправка связки iap_link через ядро (паттерн IapAnalytics.SafeReport): fire-and-forget
        /// под try/catch — строка аналитики не может ломать сверку прав. Пустой список чеков
        /// тоже отправляется: «у покупателя нет чеков» — валидная связка (требование ТЗ).
        /// </summary>
        private void ReportIapLink(IapReconcileResult result)
        {
            if (string.IsNullOrEmpty(_amazonUserId))
            {
                Debug.Log("[AMZNGoDSDK] iap_link skipped — AmazonUserData.UserId not received from store");
                return;
            }

            // Analytics берётся из реестра напрямую (фасад модулям недоступен после
            // разрезания на per-module сборки); прежний фасадный гард был только `?.`.
#if AMZN_ANALYTICS_ENABLED
            try
            {
                var receiptIds = new List<string>(result.Receipts.Count);
                foreach (var receipt in result.Receipts)
                    receiptIds.Add(receipt.ReceiptId);

                SdkModuleRegistry.Get<AnalyticsModule>()?.TrackIapLink(_amazonUserId, receiptIds);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[AMZNGoDSDK] iap_link report failed: {e.Message}");
            }
#endif
        }

        private void ProcessRestoredReceipt(PurchaseReceipt receipt)
        {
            // Чеки страницы уже нормализованы при приёме; повторный вызов идемпотентен.
            if (!TryResolveAndNormalize(receipt, out var product))
            {
                LogUnknownReceipt(receipt);
                return;
            }

            if (!ValidateProductType(receipt, product))
                return;

            _entitlements.MarkEverPurchased(receipt.Sku);

            switch (product.Kind)
            {
                case IapProductKind.Consumable:
                    // Невыданный расходуемый: сообщаем игре ровно один раз (журнал).
                    // Отменённый Amazon'ом (возврат) — не выдаём, но чек закрываем, иначе
                    // он будет возвращаться в истории вечно (IAP-06).
                    if (receipt.CancelDate == 0 && !_journal.IsGranted(receipt.ReceiptId))
                    {
                        _journal.MarkGranted(receipt.ReceiptId);
                        _analytics.PurchaseRestored(receipt.Sku);
                        SafeInvokePurchaseComplete(receipt.Sku);   // начисляет игра (IAP-13)
                    }
                    break;

                case IapProductKind.Subscription:
                    // Проверка раздела H ТЗ: по документации getSku возвращает родительский
                    // SKU подписки (то, что заведено в настройках), но мост нестандартный —
                    // если на устройстве Sku окажется term-ом, матчинг придётся вести по TermSku.
                    Debug.Log($"[AMZNGoDSDK] Subscription receipt: sku={receipt.Sku}, termSku={receipt.TermSku}, " +
                              $"type={receipt.ProductType}, purchase={receipt.PurchaseDate}, cancel={receipt.CancelDate}");

                    // Ветка схлопнута (IAP-02): ничего не выдаёт и не продлевает — право
                    // выражается снапшотом, периоды считает калькулятор (потолок CancelDate
                    // внутри него: оплаченные ДО отмены периоды выдаются).
                    FirePeriods(receipt, product);
                    break;

                case IapProductKind.NonConsumable:
                    break;   // право выражается снапшотом
            }

            NotifyFulfillmentSafe(receipt.ReceiptId);
        }

        private void CompleteRestoreCallbacks(bool success)
        {
            CompleteRestoreCallbacks(TakeRestoreCallbacks(), success);
        }

        private List<Action<bool>> TakeRestoreCallbacks()
        {
            if (_restoreCallbacks.Count == 0)
                return null;

            var callbacks = new List<Action<bool>>(_restoreCallbacks);
            _restoreCallbacks.Clear();
            return callbacks;
        }

        private static void CompleteRestoreCallbacks(List<Action<bool>> callbacks, bool success)
        {
            if (callbacks == null)
                return;
            foreach (var callback in callbacks)
            {
                try { callback?.Invoke(success); }
                catch (Exception e) { Debug.LogError($"[AMZNGoDSDK] Restore callback threw: {e}"); }
            }
        }

        #endregion

        #region Receipt helpers

        /// <summary>
        /// Матчинг чека к настройкам с нормализацией SKU: если фолбэк каталога (term SKU
        /// подписки, раздел H ТЗ) сматчил чек не по точному Sku, receipt.Sku приводится к
        /// настроенному ProductId — снапшот прав, журналы и события игры живут в одном
        /// пространстве SKU. Идемпотентно; null-чек безопасен.
        /// </summary>
        private bool TryResolveAndNormalize(PurchaseReceipt receipt, out IapConfiguredProduct product)
        {
            if (!_catalog.TryResolveReceipt(receipt, out product))
                return false;

            if (!string.Equals(receipt.Sku, product.ProductId, StringComparison.Ordinal))
            {
                Debug.LogWarning($"[AMZNGoDSDK] Receipt sku '{receipt.Sku}' (termSku '{receipt.TermSku}') " +
                                 $"matched to configured product '{product.ProductId}' — sku normalized");
                receipt.Sku = product.ProductId;
            }

            return true;
        }

        /// <summary>
        /// Неизвестный чек НЕ закрываем (IAP-05): раньше он получал NotifyFulfillment и
        /// сгорал без выдачи навсегда. Незакрытый вернётся при следующем запуске — и будет
        /// обработан, когда продукт появится в настройках.
        /// </summary>
        private void LogUnknownReceipt(PurchaseReceipt receipt)
        {
            Debug.LogError($"[AMZNGoDSDK] Receipt for unconfigured product '{receipt.Sku}' " +
                           $"(type {receipt.ProductType}). NOT fulfilling — add the product to SDK Settings.");
        }

        /// <summary>Сверка типа из настроек с тем, что говорит Amazon (IAP-05): при
        /// расхождении — внятная ошибка, чек не обрабатывается и не закрывается.</summary>
        private bool ValidateProductType(PurchaseReceipt receipt, IapConfiguredProduct product)
        {
            if (string.IsNullOrEmpty(receipt.ProductType))
                return true;   // старые стабы/тесты тип не заполняют — не повод жечь чек

            string expected = product.Kind switch
            {
                IapProductKind.Subscription => "SUBSCRIPTION",
                IapProductKind.Consumable => "CONSUMABLE",
                _ => "ENTITLED",
            };

            if (receipt.ProductType == expected)
                return true;

            Debug.LogError($"[AMZNGoDSDK] Product type mismatch for '{receipt.Sku}': configured as {expected}, " +
                           $"Amazon says {receipt.ProductType}. Receipt NOT processed — fix the product type in SDK Settings.");
            return false;
        }

        private void NotifyFulfillmentSafe(string receiptId)
        {
            if (_gateway.TryNotifyFulfillment(receiptId, out var error))
            {
                _journal.ClearPendingFulfillment(receiptId);
                return;
            }

            // Не рвём обработку остальных чеков (IAP-03). Выдача уже случилась и записана,
            // поэтому повтор подтверждения при старте ничего не выдаст заново (IAP-12).
            Debug.LogWarning($"[AMZNGoDSDK] NotifyFulfillment failed for {receiptId}: {error} — queued for retry");
            _journal.MarkPendingFulfillment(receiptId);
        }

        private void RetryPendingFulfillments()
        {
            var pending = _journal.PendingFulfillment;
            if (pending.Count == 0)
                return;

            Debug.Log($"[AMZNGoDSDK] Retrying {pending.Count} pending fulfillment(s)");
            foreach (var receiptId in new List<string>(pending))
                NotifyFulfillmentSafe(receiptId);
            _journal.SaveIfDirty();
        }

        /// <summary>
        /// Оплаченные периоды подписки (IAP-14). Единственная точка выдачи для обеих веток —
        /// живой покупки и восстановления: если бы живая покупка выдавала мимо журнала,
        /// следующий запуск выдал бы второй раз.
        /// </summary>
        private void FirePeriods(PurchaseReceipt receipt, IapConfiguredProduct product)
        {
            if (product.Kind != IapProductKind.Subscription)
                return;

            if (product.TermDays <= 0)
            {
                // Барьеры IAP-15 (окно настроек + билд-гард) сюда не пускают; если срок всё
                // же приехал нулевым — не начисляем и говорим об этом, а не подставляем 1.
                Debug.LogError($"[AMZNGoDSDK] Subscription '{product.ProductId}' has no TermDays — periods are NOT accrued. " +
                               "Set Term (days) in AMZN GoD → SDK Settings.");
                return;
            }

            // Без доверенного времени не выдаём ничего — ждём сети (часы устройства игрок
            // может перевести). Живая покупка к этому моменту уже поставила якорь журнала,
            // поэтому OnTrustedTimeAvailable доначислит с нуля; восстановленные чеки без
            // записи в журнале сознательно идут по правилу засева (только текущий период).
            var now = SdkTrustedTime.UtcNow;
            if (now == null)
                return;

            // Эффективный срок: тестовый TestTermMinutes (если задан) выражается дробными
            // днями — «подписка на 10 минут» для проверки продлений реальным временем.
            double termDays = product.EffectiveTermDays;

            bool hasEntry = _journal.TryGetLastFiredPeriod(receipt.ReceiptId, out int lastFired);
            var toFire = IapSubscriptionPeriods.PeriodsToFire(
                receipt.PurchaseDate, termDays, receipt.CancelDate, receipt.DeferredDate,
                now.Value, hasEntry, lastFired);

            foreach (var index in toFire)
            {
                // Журнал до события: при краше между ними период выдастся повторно после
                // рестарта (журнал не успел на диск) — теряем в пользу игрока, не наоборот.
                _journal.SetLastFiredPeriod(receipt.ReceiptId, index);

                var period = new IapPeriodStarted(
                    receipt.Sku, receipt.ReceiptId, index,
                    IapSubscriptionPeriods.PeriodStartUtc(receipt.PurchaseDate, termDays, index));

                Debug.Log($"[AMZNGoDSDK] Paid period started: {receipt.Sku} #{index}");

                // IAP-30: продление — в аналитику (журнал выше гарантирует «ровно один раз
                // на период», перезапуски не дублируют). Нулевой период — сама покупка, у
                // неё уже есть iap_purchase_success.
                if (index >= 1)
                    _analytics.SubscriptionRenewed(receipt.Sku, index);

                RaisePeriodStarted(period);
            }
        }

        private void OnTrustedTimeAvailable()
        {
            PurgeExpiredAttempts();

            if (_lastReceipts == null)
                return;

            // Тот же фильтр, что и в основном пути: расхождение типа продукта не должно
            // обходиться через отложенное доначисление (старт без сети).
            foreach (var receipt in _lastReceipts)
                if (TryResolveAndNormalize(receipt, out var product) && ValidateProductType(receipt, product))
                    FirePeriods(receipt, product);

            _journal.SaveIfDirty();
        }

        #endregion

        #region Lifecycle

        private void OnDisable()
        {
            // Disabling a component does not stop its coroutines; deactivating its
            // GameObject does. Preserve work only for the latter lifecycle transition.
            if (gameObject.activeInHierarchy)
                return;
            _reconcileRetry?.SuspendForDeactivation();
            _catalogRetry?.SuspendForDeactivation();
        }

        private void OnEnable()
        {
            if (!Enabled)
                return;
            _reconcileRetry?.ResumeAfterActivation();
            _catalogRetry?.ResumeAfterActivation();
        }

        private void OnDestroy()
        {
            if (ReferenceEquals(_instance, this))
                _instance = null;
        }

        private void Update()
        {
            if (_licenseCheck.TryTimeout(Time.realtimeSinceStartup))
            {
                ReadAppstoreSdkMode();
                Debug.LogWarning($"[AMZNGoDSDK] VerifyLicense: no response in {LicenseResponseTimeoutSeconds:0} s, " +
                                 $"AppstoreSDKMode: {_appstoreSdkMode}");
            }

            if (!_noResponse.HasEntries)
                return;

            // 90 с ПЕРЕДНЕГО ПЛАНА без ответа на покупку мини-игры → no_response и сверка.
            var expired = _noResponse.Tick(Time.realtimeSinceStartup);
            if (expired == null)
                return;

            foreach (var clickId in expired)
            {
                try
                {
                    if (Hub.NoResponse(clickId) && _serviceReady)
                        StartReconcile(null);
                }
                catch (Exception e)
                {
                    Debug.LogError($"[AMZNGoDSDK] no_response report threw: {e}");
                }
            }
        }

        private void OnApplicationPause(bool paused)
        {
            if (!Enabled)
                return;

            _noResponse.SetPaused(paused, Time.realtimeSinceStartup);

            if (paused)
            {
                _journal.SaveIfDirty();
                _entitlements.SaveIfDirty();
                return;
            }

            OnForeground();
        }

        private void OnApplicationFocus(bool focused)
        {
            if (!Enabled)
                return;

            _noResponse.SetFocused(focused, Time.realtimeSinceStartup);

            if (focused)
                OnForeground();
        }

        private void OnForeground()
        {
            if (!_serviceReady)
                return;

            // Брошенный диалог покупки не должен блокировать магазин (IAP-21), но сам
            // диалог Amazon — оверлей: возврат из него тоже даёт pause/focus. Сбрасываем
            // только протухший лок — безусловный сброс терял бы SKU для атрибуции отказа
            // (почти каждая реальная отмена уходила бы как sku=unknown) и выключал лок.
            if (_pendingPurchaseSku != null
                && Time.realtimeSinceStartup - _pendingPurchaseStartedRealtime >= PendingPurchaseWindowSeconds)
            {
                _pendingPurchaseSku = null;
                _pendingPurchaseRequestId = null;
            }

            // IAP-32: пока прогон сверки в полёте, грейс не оценивается — решение примет её
            // исход (успех обновит отметку, исчерпание ретраев снимет доступ). Критично на
            // старте: OnApplicationFocus(true) приходит и при запуске, и без этой проверки
            // грейс сработал бы по старой отметке до завершения первой сверки — то самое
            // мигание, ради которого вызов убран из Initialize.
            if (_reconcileSession == null)
                ApplyGrace();

            _reconcileRetry.OnForeground();
            _catalogRetry.OnForeground();

            if (!SdkTrustedTime.HasFreshTime)
                StartCoroutine(SdkTrustedTime.FetchOnce());

            // Пока открыты попытки покупки мини-игр (ждём родителя, ждём чек, покупка без
            // ответа) — сверка на КАЖДОМ фореграунде, но не чаще раза в минуту: одобрение
            // родителя иначе доезжало бы до игры только с пятиминутной пересверкой.
            float now = Time.realtimeSinceStartup;
            bool openAttempts = now - _lastOpenAttemptsReconcileRealtime >= IapHubConfig.OpenAttemptsReconcileIntervalSeconds
                                && now - _lastReconcileRealtime >= IapHubConfig.OpenAttemptsReconcileIntervalSeconds
                                && HasAttemptsAwaitingReconcile();
            if (openAttempts)
                _lastOpenAttemptsReconcileRealtime = now;

            // Продление, случившееся пока приложение было в фоне, иначе не заметить до
            // перезапуска процесса (IAP-11).
            if (now - _lastReconcileRealtime > ReconcileStaleSeconds || openAttempts)
                StartReconcile(null);
        }

        public override void Cleanup()
        {
            _reconcileRetry?.Cancel();
            _catalogRetry?.Cancel();
            _reconcileSession = null;
            _serviceReady = false;
            IsInitialized = false;
            SdkTrustedTime.OnFirstFreshTime -= OnTrustedTimeAvailable;
            _gateway?.ReleaseListeners();
            _noResponse.Clear();
            _debugInFlight.Clear();
            CompleteRestoreCallbacks(false);
            HideSubscriptionBanner();
        }

        #endregion

        #region Subscription Banner

        private SubscriptionBannerPresenter _bannerPresenter;

        /// <summary>
        /// Баннер подписки появился на экране (true) или убран (false). Ядро прячет по нему
        /// рекламный баннер: нативный MAX рисуется поверх любого Unity UI.
        /// </summary>
        public event Action<bool> SubscriptionBannerVisibilityChanged;

        internal void NotifySubscriptionBannerVisibility(bool visible) =>
            SubscriptionBannerVisibilityChanged?.Invoke(visible);

        /// <summary>Seconds until the banner's close button appears (SDK Settings → In-App Purchase).</summary>
        internal float SubscriptionBannerCloseButtonDelay =>
            InAppPurchaseSettingData.NormalizeSubscriptionBannerCloseButtonDelay(
                settings != null
                    ? settings.SubscriptionBannerCloseButtonDelay
                    : InAppPurchaseSettingData.DefaultSubscriptionBannerCloseButtonDelay);

        /// <summary>
        /// SKU настроен как включённая подписка. Сверяем с настройками, а не с каталогом:
        /// каталог заполняется в Initialize, а баннер просят и раньше — на старте игры.
        /// </summary>
        internal bool IsSubscriptionProduct(string sku)
        {
            if (string.IsNullOrWhiteSpace(sku) || settings?.SubscriptionProducts == null)
                return false;

            sku = sku.Trim();
            foreach (var product in settings.SubscriptionProducts)
            {
                if (product != null && product.Enabled
                    && string.Equals(product.ProductId?.Trim(), sku, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        /// <summary>Включённые подписки из настроек — в порядке SDK Settings, без повторов.</summary>
        internal List<string> GetSubscriptionProductIds()
        {
            var ids = new List<string>();
            if (settings?.SubscriptionProducts == null)
                return ids;

            foreach (var product in settings.SubscriptionProducts)
            {
                string id = product?.ProductId?.Trim();
                if (product != null && product.Enabled && !string.IsNullOrEmpty(id) && !ids.Contains(id))
                    ids.Add(id);
            }

            return ids;
        }

        /// <summary>
        /// Баннер подписки; sku = null — включённые подписки по кругу. Правила показа см.
        /// <see cref="SubscriptionBannerPresenter"/>.
        /// </summary>
        public bool ShowSubscriptionBanner(string sku, string placement, Action<bool> onClosed) =>
            Enabled && EnsureBannerPresenter().Show(sku, placement, onClosed);

        /// <summary>Баннер одной из пар (SKU, плейсмент) — по кругу между вызовами с тем же набором.</summary>
        public bool ShowSubscriptionBanner(IReadOnlyList<(string sku, string placement)> banners, Action<bool> onClosed) =>
            Enabled && EnsureBannerPresenter().Show(banners, onClosed);

        private SubscriptionBannerPresenter EnsureBannerPresenter()
        {
            if (_bannerPresenter == null)
            {
                _bannerPresenter = gameObject.AddComponent<SubscriptionBannerPresenter>();
                _bannerPresenter.Bind(this);
            }

            return _bannerPresenter;
        }

        public void HideSubscriptionBanner()
        {
            if (_bannerPresenter != null)
                _bannerPresenter.Hide();
        }

        public bool IsSubscriptionBannerVisible => _bannerPresenter != null && _bannerPresenter.IsVisible;

        #endregion

        #region State API

        /// <summary>Порог грейса складывается из базы и срока периода подписки: у разовых
        /// покупок и SKU вне конфига добавка нулевая (см. IapEntitlementStore.EvaluateGrace).</summary>
        private int TermDaysFor(string sku) =>
            _catalog.TryResolve(sku, out var product) ? product.TermDays : 0;

        public IapEntitlementState GetEntitlementState(string productId) =>
            _entitlements.GetState(productId);

        public IapEntitlement GetEntitlement(string productId) =>
            _entitlements.GetEntitlement(productId);

        /// <summary>
        /// Legacy-bool: пока состояние Unknown, отдаёт последнее сохранённое значение, а НЕ
        /// false — иначе каждый запуск начинался бы с того, что подписчик на пару секунд
        /// теряет премиум (IAP-02/IAP-11).
        /// </summary>
        public bool IsSubscribed(string productId) =>
            _entitlements.GetEffectiveAccess(productId);

        public bool HasSubscription(string productId) =>
            IsSubscribed(productId);

        /// <summary>
        /// Отвечает ИДЕНТИЧНО IsSubscribed (IAP-07: раньше методы врали в разные стороны).
        /// Только долгоживущие права: чеки расходуемых Amazon возвращает вечно, и по ним
        /// HasReceipt был бы навсегда true при давно потраченном балансе. «Покупал ли
        /// когда-либо» — <see cref="HasEverPurchased"/>.
        /// </summary>
        public bool HasReceipt(string productId) =>
            _entitlements.GetEffectiveAccess(productId);

        public bool HasEverPurchased(string productId) =>
            _entitlements.HasEverPurchased(productId) || IsDebugOwned(productId);

        public ProductData GetProduct(string productId) => _catalog.GetProduct(productId);

        /// <summary>Строка цены от Amazon; у подписки с заданным Term SKU — цена term SKU. Null, пока цены нет.</summary>
        public string GetPriceDisplay(string productId) => _catalog.GetPriceDisplay(productId);

        public IEnumerable<ProductData> GetAllProducts() => _catalog.GetAllProducts();

        #endregion

        #region Mini-game hub

        // Мини-игра хаба — подписка или разовая покупка с непустым MiniGameId в настройках
        // сборки. Каталог есть сразу, без сети и до Initialize: он в сборке.

        /// <summary>Мини-игры из настроек сборки, в порядке настроек (включая выключенные).</summary>
        public IReadOnlyList<IapMiniGameProduct> GetMiniGameProducts()
        {
            EnsureCatalogConfigured();
            return _catalog.MiniGameProducts;
        }

        public bool IsMiniGameSku(string sku)
        {
            EnsureCatalogConfigured();
            return _catalog.IsMiniGameSku(sku);
        }

        /// <summary>
        /// Владение мини-игрой. Разовая покупка: сохранённое 'E' или 'G' — в отличие от
        /// <see cref="HasReceipt"/> неделя без сверки доступ не снимает, закрывает только
        /// снапшот сверки (возврат или отмена, подтверждённые Amazon). Подписка: только
        /// действующее право ('E') — срок истёк без продления или сработал грейс, и игра закрыта.
        /// </summary>
        public bool IsOwnedOrInGrace(string sku) =>
            IsSubscriptionSku(sku)
                // Подписка: игра открыта, пока право действует. Офлайн-грейс её закрывает —
                // иначе планшет без сети держал бы мини-игру сколько угодно без оплаты.
                ? _entitlements.GetEffectiveAccess(sku) || IsDebugOwned(sku)
                : _entitlements.HasStoredAccessOrGrace(sku) || IsDebugOwned(sku);

        private bool IsSubscriptionSku(string sku)
        {
            EnsureCatalogConfigured();
            return _catalog.TryResolve(sku, out var product) && product.Kind == IapProductKind.Subscription;
        }

        /// <summary>
        /// На этой установке уже применялась полная сверка с Amazon: известно, чем игрок
        /// владеет (флаг переживает перезапуск, в отличие от <see cref="IsRestored"/>).
        /// </summary>
        public bool HasReconciledOnThisInstall
        {
            get
            {
                if (DebugPurchasesActive)
                    return true;   // при отладочных покупках владение известно по определению

                if (!_reconciledOnceLoaded)
                {
                    _reconciledOnceLoaded = true;
                    _reconciledOnce = PlayerPrefs.GetInt(IapPrefsKeys.ReconciledOnce, 0) == 1;
                }

                return _reconciledOnce;
            }
        }

        /// <summary>Режим Appstore SDK (SANDBOX / PRODUCTION), прочитанный при инициализации; "unknown", если не удалось.</summary>
        public string AppstoreSdkMode => _appstoreSdkMode;

        /// <summary>Есть открытая попытка покупки этого SKU, ждущая одобрения родителя, моложе maxAgeDays.</summary>
        public bool HasOpenPendingAttempt(string sku, double maxAgeDays)
        {
            try
            {
                return _attempts.HasOpenPending(sku, maxAgeDays, DeviceNowMs(), TrustedNowMs());
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[AMZNGoDSDK] IAP attempt journal read failed: {e.Message}");
                return false;
            }
        }

        /// <summary>Покупка этого SKU начата, и по ней ещё нет ни результата, ни no_response.</summary>
        public bool IsPurchaseInFlight(string sku) =>
            !string.IsNullOrEmpty(sku) && (_noResponse.IsInFlight(sku) || _debugInFlight.Contains(sku));

        /// <summary>
        /// Каждый исход попытки покупки мини-игры: живой ответ, локальная блокировка, pending,
        /// no_response и результаты, найденные сверкой (включая Restored). Без доигрывания.
        /// </summary>
        public void AddPurchaseResultListener(Action<IapPurchaseOutcome> listener)
        {
            if (listener != null && !_purchaseResultListeners.Contains(listener))
                _purchaseResultListeners.Add(listener);
        }

        public void RemovePurchaseResultListener(Action<IapPurchaseOutcome> listener)
        {
            if (listener != null)
                _purchaseResultListeners.Remove(listener);
        }

        /// <summary>
        /// Набор открытых (E/G) мини-игр изменился: покупка, сверка, возврат. Первый раз —
        /// после первой сверки в сессии. Переход 'E' → 'G' набор не меняет.
        /// </summary>
        public void AddMiniGamesOwnedChangedListener(Action listener)
        {
            if (listener != null && !_miniGamesOwnedChangedListeners.Contains(listener))
                _miniGamesOwnedChangedListeners.Add(listener);
        }

        public void RemoveMiniGamesOwnedChangedListener(Action listener)
        {
            if (listener != null)
                _miniGamesOwnedChangedListeners.Remove(listener);
        }

        private void EnsureCatalogConfigured()
        {
            if (!_catalog.IsConfigured && settings != null)
                _catalog.Configure(settings);
        }

        private static long DeviceNowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        private static readonly DateTime UnixEpochUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>Доверенное время в мс или 0, пока в сессии его нет.</summary>
        private static long TrustedNowMs()
        {
            var now = SdkTrustedTime.UtcNow;
            return now == null ? 0 : (long)(now.Value - UnixEpochUtc).TotalMilliseconds;
        }

        private IapHubPurchaseTracker Hub
        {
            get
            {
                if (_hub != null)
                    return _hub;

                _hub = new IapHubPurchaseTracker(_attempts)
                {
                    DeviceNowMs = DeviceNowMs,
                    TrustedNowMs = TrustedNowMs,
                    ResolveMiniGameId = sku =>
                    {
                        EnsureCatalogConfigured();
                        return _catalog.GetMiniGameId(sku);
                    },
                    ResolvePriceDisplay = sku => _catalog.GetPriceDisplay(sku),
                    ResolvePriceUsd = sku => _catalog.TryResolve(sku, out var product) ? product.PriceUsd : 0f,
                    AppstoreSdkMode = () => _appstoreSdkMode,
                    SendStart = SendHubPurchaseStart,
                    SendResult = SendHubPurchaseResult,
                    Outcome = RaisePurchaseResult,
                };
                return _hub;
            }
        }

        // Отправка на бэкенд — как ReportIapLink: модуль аналитики из реестра. Исключения
        // ловит трекер: строка аналитики не может ломать покупку. Аналитики нет (выключена
        // при сборке или в настройках, не поднята) — событие считается принятым, журнал
        // продвигается: иначе попытки не закрывались бы никогда.

        private static bool SendHubPurchaseStart(IapPurchaseEventData data)
        {
#if AMZN_ANALYTICS_ENABLED
            var analytics = SdkModuleRegistry.Get<AnalyticsModule>();
            return analytics == null || !analytics.Enabled || analytics.TrackIapPurchaseStart(data);
#else
            return true;
#endif
        }

        private static bool SendHubPurchaseResult(IapPurchaseEventData data)
        {
#if AMZN_ANALYTICS_ENABLED
            var analytics = SdkModuleRegistry.Get<AnalyticsModule>();
            return analytics == null || !analytics.Enabled || analytics.TrackIapPurchaseResult(data);
#else
            return true;
#endif
        }

        /// <summary>
        /// Appstore SDK узнаёт свой режим (SANDBOX / PRODUCTION) только после ответа на
        /// VerifyLicense, поэтому режим читается в обработчике ответа. Ничего не блокирует:
        /// статус лицензии идёт только в лог, покупка до ответа уходит с режимом, известным
        /// на тот момент.
        /// </summary>
        private void StartLicenseCheck()
        {
            if (!_licenseCheck.TryBegin(Time.realtimeSinceStartup))
                return;

            if (_gateway.TryVerifyLicense(OnLicenseResponse, out var error))
                return;

            _licenseCheck.Fail();
            ReadAppstoreSdkMode();

            string message = $"[AMZNGoDSDK] VerifyLicense: call failed ({error}), AppstoreSDKMode: {_appstoreSdkMode}";

            // В редакторе плагин Amazon — заглушка, вызов падает всегда.
            if (Application.isEditor)
                Debug.Log(message);
            else
                Debug.LogWarning(message);
        }

        private void OnLicenseResponse(LicenseResponse response)
        {
            // Ответ после истёкшего ожидания всё равно полезен: режим теперь известен.
            _licenseCheck.Complete();
            ReadAppstoreSdkMode();
            Debug.Log($"[AMZNGoDSDK] VerifyLicense: {response?.Status ?? "null"}, AppstoreSDKMode: {_appstoreSdkMode}");
        }

        private void ReadAppstoreSdkMode()
        {
            try
            {
                if (_gateway.TryGetAppstoreSdkMode(out var mode) && !string.IsNullOrEmpty(mode))
                    _appstoreSdkMode = mode;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[AMZNGoDSDK] GetAppstoreSDKMode failed: {e.Message}");
            }
        }

        private void MarkReconciledOnce()
        {
            if (_reconciledOnceLoaded && _reconciledOnce)
                return;

            _reconciledOnceLoaded = true;
            _reconciledOnce = true;
            PlayerPrefs.SetInt(IapPrefsKeys.ReconciledOnce, 1);
            PlayerPrefs.Save();
        }

        private void PurgeExpiredAttempts()
        {
            try
            {
                int removed = _attempts.PurgeExpired(DeviceNowMs(), TrustedNowMs());
                if (removed > 0)
                    Debug.Log($"[AMZNGoDSDK] IAP attempt journal: {removed} expired attempt(s) dropped");
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[AMZNGoDSDK] IAP attempt journal purge failed: {e.Message}");
            }
        }

        private bool HasAttemptsAwaitingReconcile()
        {
            try
            {
                return _attempts.NeedsFrequentReconcile(DeviceNowMs());
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Обёртки ниже — под try/catch: журнал и события хаба не могут ломать покупку.

        private IapAttemptRecord BeginHubAttempt(string sku, IapPurchaseContext ctx)
        {
            try
            {
                return Hub.Begin(sku, ctx, HasEverPurchased(sku));
            }
            catch (Exception e)
            {
                Debug.LogError($"[AMZNGoDSDK] IAP attempt journal write threw for {sku}: {e}");
                return null;
            }
        }

        private void HubBlocked(IapAttemptRecord attempt, string reason)
        {
            if (attempt == null)
                return;

            try { Hub.Blocked(attempt, reason); }
            catch (Exception e) { Debug.LogError($"[AMZNGoDSDK] Purchase result (blocked) report threw: {e}"); }
        }

        private void HubStarted(IapAttemptRecord attempt, string requestId, bool startNoResponseTimer)
        {
            if (attempt == null)
                return;

            try
            {
                Hub.Started(attempt, requestId);
                if (startNoResponseTimer)
                    _noResponse.Start(attempt.ClickId, attempt.Sku, Time.realtimeSinceStartup);
            }
            catch (Exception e)
            {
                Debug.LogError($"[AMZNGoDSDK] Purchase start report threw: {e}");
            }
        }

        /// <summary>Ответ на покупку → запись журнала (RequestId → SKU чека → SKU текущей покупки).</summary>
        private IapAttemptRecord FindHubAttempt(PurchaseResponse response, string pendingSku, bool foreign)
        {
            try
            {
                var attempt = Hub.FindForResponse(response.RequestId, response.PurchaseReceipt?.Sku, pendingSku, foreign);
                if (attempt != null)
                    _noResponse.Stop(attempt.ClickId);   // ответ пришёл
                return attempt;
            }
            catch (Exception e)
            {
                Debug.LogError($"[AMZNGoDSDK] IAP attempt journal lookup threw: {e}");
                return null;
            }
        }

        private void HubLiveWithoutReceipt(IapAttemptRecord attempt, string status)
        {
            if (attempt == null)
                return;   // ответ без чека и без записи — не попытка мини-игры

            try { Hub.LiveWithoutReceipt(attempt, status); }
            catch (Exception e) { Debug.LogError($"[AMZNGoDSDK] Purchase result report threw: {e}"); }
        }

        private void HubLiveError(IapAttemptRecord attempt, string status, string reason)
        {
            if (attempt == null)
                return;

            try { Hub.LiveError(attempt, status, reason); }
            catch (Exception e) { Debug.LogError($"[AMZNGoDSDK] Purchase result report threw: {e}"); }
        }

        private void HubLiveReceipt(IapAttemptRecord attempt, string sku, PurchaseResponse response, PurchaseReceipt receipt)
        {
            try
            {
                // Id покупателя — из ответа, на котором пришёл чек, иначе последний известный.
                string userId = !string.IsNullOrEmpty(response.AmazonUserData?.UserId)
                    ? response.AmazonUserData.UserId
                    : _amazonUserId;

                Hub.LiveReceipt(attempt, sku, response.Status, receipt.ReceiptId, receipt.PurchaseDate, userId);
            }
            catch (Exception e)
            {
                Debug.LogError($"[AMZNGoDSDK] Purchase result report threw: {e}");
            }
        }

        /// <summary>
        /// Проход по действующим чекам полной сверки: неотчитанный чек мини-игры (или SKU
        /// открытой попытки) даёт результат по своей попытке либо restored.
        /// </summary>
        private void ReportHubReconcileReceipts(IapReconcileResult result)
        {
            try
            {
                // Попытку покупки в полёте сверка пропускает: её закроет живой ответ.
                IapAttemptRecord inFlight = null;
                if (_pendingPurchaseSku != null
                    && Time.realtimeSinceStartup - _pendingPurchaseStartedRealtime < PendingPurchaseWindowSeconds)
                    inFlight = _attempts.FindInFlight(_pendingPurchaseRequestId, _pendingPurchaseSku);

                foreach (var receipt in result.Receipts)
                {
                    if (receipt.CancelDate != 0)
                        continue;

                    try
                    {
                        Hub.ReconcileReceipt(receipt.Sku, receipt.ReceiptId, receipt.PurchaseDate, _amazonUserId, inFlight);
                    }
                    catch (Exception e)
                    {
                        Debug.LogError($"[AMZNGoDSDK] Purchase result report for receipt {receipt.ReceiptId} threw: {e}");
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"[AMZNGoDSDK] Purchase results after reconciliation threw: {e}");
            }
        }

        private void RaisePurchaseResult(IapPurchaseOutcome outcome)
        {
            // Любой результат, кроме самого no_response, снимает попытку с таймера.
            if (outcome.Result != MiniGamePurchaseOutcome.NoResponse && !string.IsNullOrEmpty(outcome.Context?.ClickId))
                _noResponse.Stop(outcome.Context.ClickId);

            foreach (var listener in _purchaseResultListeners.ToArray())
            {
                try { listener(outcome); }
                catch (Exception e) { Debug.LogError($"[AMZNGoDSDK] Purchase result listener threw: {e}"); }
            }
        }

        /// <summary>
        /// Сравнивает набор открытых мини-игр с прошлым оповещением и сообщает об изменении.
        /// establish: можно ли этим вызовом сделать ПЕРВОЕ оповещение сессии (сверка — да;
        /// живая покупка до первой сверки — нет, сверка следом сообщит сама).
        /// </summary>
        private void RefreshOwnedMiniGames(bool establish, bool force = false)
        {
            try
            {
                if (_ownedMiniGames == null && !establish)
                    return;

                var current = new HashSet<string>();
                foreach (var product in GetMiniGameProducts())
                    if (IsOwnedOrInGrace(product.Sku))
                        current.Add(product.Sku);

                bool changed = force || _ownedMiniGames == null || !_ownedMiniGames.SetEquals(current);
                _ownedMiniGames = current;
                if (!changed)
                    return;

                foreach (var listener in _miniGamesOwnedChangedListeners.ToArray())
                {
                    try { listener(); }
                    catch (Exception e) { Debug.LogError($"[AMZNGoDSDK] MiniGamesOwnedChanged listener threw: {e}"); }
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"[AMZNGoDSDK] MiniGamesOwnedChanged threw: {e}");
            }
        }

        #endregion

        #region Debug purchases

        // Покупки мини-игр без Amazon — для проверки хаба в редакторе и debug-сборках.
        // В релизной сборке путь выключен целиком, что бы ни было записано в делегат.

        /// <summary>
        /// Отладочный диалог покупки: (sku, confirm). confirm(true) — «купил», confirm(false) —
        /// «отменил»; повторный вызов confirm игнорируется. Работает только в редакторе и
        /// debug-сборках (см. <see cref="DebugPurchasesActive"/>).
        /// </summary>
        public static Action<string, Action<bool>> DebugPurchaseDialog { get; set; }

        private static bool DebugPurchasesAllowed => Application.isEditor || Debug.isDebugBuild;

        /// <summary>Покупки мини-игр идут через <see cref="DebugPurchaseDialog"/>, а не через Amazon.</summary>
        public static bool DebugPurchasesActive => DebugPurchasesAllowed && DebugPurchaseDialog != null;

        // SKU, «купленные» отладочно. Отдельно от стора прав: снапшот настоящей сверки их
        // не видит и не снимает.
        private static HashSet<string> _debugOwned;

        private static HashSet<string> DebugOwned()
        {
            if (_debugOwned != null)
                return _debugOwned;

            _debugOwned = new HashSet<string>();
            var raw = PlayerPrefs.GetString(IapPrefsKeys.DebugOwned, "");
            foreach (var sku in raw.Split(new[] { IapPrefsKeys.LineSep }, StringSplitOptions.RemoveEmptyEntries))
                _debugOwned.Add(sku);
            return _debugOwned;
        }

        private static void SaveDebugOwned()
        {
            PlayerPrefs.SetString(IapPrefsKeys.DebugOwned, string.Join(IapPrefsKeys.LineSep.ToString(), DebugOwned()));
            PlayerPrefs.Save();
        }

        private static bool IsDebugOwned(string sku) =>
            !string.IsNullOrEmpty(sku) && DebugPurchasesAllowed && DebugOwned().Contains(sku);

        /// <summary>
        /// Сброс отладочных покупок: набор «купленных» SKU, журнал попыток и список отчитанных
        /// чеков. Затем MiniGamesOwnedChanged, если модуль поднят. Только редактор и debug-сборки.
        /// </summary>
        public static void DebugResetPurchases()
        {
            if (!DebugPurchasesAllowed)
                return;

            DebugOwned().Clear();
            PlayerPrefs.DeleteKey(IapPrefsKeys.DebugOwned);
            PlayerPrefs.DeleteKey(IapPrefsKeys.HubAttempts);
            PlayerPrefs.DeleteKey(IapPrefsKeys.HubReportedReceipts);
            PlayerPrefs.Save();

            var module = _instance;
            if (module == null)
                return;

            module._attempts.Clear();
            module._noResponse.Clear();
            module._debugInFlight.Clear();
            module.RefreshOwnedMiniGames(establish: true, force: true);
        }

        /// <summary>
        /// Отладочная покупка мини-игры: тот же журнал и те же события, что у настоящей, но
        /// вместо TryPurchase — диалог игры. Проверки, которым нужен сервис Amazon, пропущены;
        /// «товар неизвестен / выключен» и «покупка уже идёт» — на месте. Таймера no_response нет.
        /// </summary>
        private void BuyProductDebug(string sku, IapAttemptRecord attempt)
        {
            EnsureCatalogConfigured();

            if (!_catalog.CanBuy(sku))
            {
                Debug.LogError($"[AMZNGoDSDK] Product not registered or disabled: {sku}");
                _analytics.PurchaseBlocked(sku, "product_not_registered");
                HubBlocked(attempt, "product_not_registered");
                return;
            }

            if (_debugInFlight.Count > 0
                || (_pendingPurchaseSku != null
                    && Time.realtimeSinceStartup - _pendingPurchaseStartedRealtime < PendingPurchaseWindowSeconds))
            {
                Debug.LogWarning($"[AMZNGoDSDK] Purchase already in progress, rejecting {sku}");
                _analytics.PurchaseBlocked(sku, "purchase_in_progress");
                HubBlocked(attempt, "purchase_in_progress");
                return;
            }

            var dialog = DebugPurchaseDialog;
            string clickId = attempt.ClickId;

            HubStarted(attempt, "debug-" + Guid.NewGuid().ToString("N"), startNoResponseTimer: false);
            _analytics.PurchaseStarted(sku);
            _debugInFlight.Add(sku);

            bool answered = false;
            Action<bool> confirm = confirmed =>
            {
                if (answered)
                    return;   // второй вызов игнорируется
                answered = true;
                CompleteDebugPurchase(sku, clickId, confirmed);
            };

            try
            {
                dialog(sku, confirm);
            }
            catch (Exception e)
            {
                Debug.LogError($"[AMZNGoDSDK] DebugPurchaseDialog threw for {sku}: {e}");
                confirm(false);
            }
        }

        private void CompleteDebugPurchase(string sku, string clickId, bool confirmed)
        {
            _debugInFlight.Remove(sku);

            // null после DebugResetPurchases посреди диалога: результат уйдёт без click_id.
            var attempt = _attempts.FindByClickId(clickId);

            if (!confirmed)
            {
                _analytics.PurchaseFailed(sku, IapAnalytics.MapAmazonStatus("FAILED"));
                HubDebugResult(attempt, sku, MiniGamePurchaseOutcome.FailedOrCancelled, "FAILED", null);
                SafeInvokePurchaseFailed(sku);
                return;
            }

            bool alreadyOwned = IsOwnedOrInGrace(sku);
            string receiptId = null;
            if (!alreadyOwned)
            {
                DebugOwned().Add(sku);
                SaveDebugOwned();
                receiptId = "debug-" + Guid.NewGuid().ToString("N");
            }

            _analytics.PurchaseSuccess(sku, alreadyOwned);
            HubDebugResult(attempt, sku,
                alreadyOwned ? MiniGamePurchaseOutcome.AlreadyOwned : MiniGamePurchaseOutcome.SuccessNew,
                alreadyOwned ? "ALREADY_PURCHASED" : "SUCCESSFUL", receiptId);
            RefreshOwnedMiniGames(establish: true);
            SafeInvokePurchaseComplete(sku);
        }

        private void HubDebugResult(IapAttemptRecord attempt, string sku, MiniGamePurchaseOutcome result,
            string status, string receiptId)
        {
            try { Hub.DebugResult(attempt, sku, result, status, receiptId, DeviceNowMs()); }
            catch (Exception e) { Debug.LogError($"[AMZNGoDSDK] Debug purchase result report threw: {e}"); }
        }

        #endregion

        #region Listeners

        // Пары Add/Remove вместо event: доигрывание последнего снимка поздним подписчикам
        // требует тела метода (IAP-11 — иначе поздний подписчик теряет событие навсегда).

        public void AddEntitlementGrantedListener(Action<IapEntitlement> listener)
        {
            if (listener == null)
                return;
            _grantedListeners.Add(listener);
            foreach (var sku in _entitlements.EntitledSkus)
                SafeInvoke(listener, _entitlements.GetEntitlement(sku));
        }

        public void RemoveEntitlementGrantedListener(Action<IapEntitlement> listener)
        {
            if (listener != null)
                _grantedListeners.Remove(listener);
        }

        public void AddEntitlementRevokedListener(Action<IapEntitlement> listener)
        {
            if (listener == null)
                return;
            _revokedListeners.Add(listener);
            foreach (var sku in _entitlements.RevokedOwnedSkus)
                SafeInvoke(listener, _entitlements.GetEntitlement(sku));
        }

        public void RemoveEntitlementRevokedListener(Action<IapEntitlement> listener)
        {
            if (listener != null)
                _revokedListeners.Remove(listener);
        }

        // Без доигрывания: защита от потери — персистентный журнал периодов, а не replay.
        public void AddPeriodStartedListener(Action<IapPeriodStarted> listener)
        {
            if (listener != null)
                _periodListeners.Add(listener);
        }

        public void RemovePeriodStartedListener(Action<IapPeriodStarted> listener)
        {
            if (listener != null)
                _periodListeners.Remove(listener);
        }

        private void RaiseGranted(string sku)
        {
            var entitlement = _entitlements.GetEntitlement(sku);
            foreach (var listener in _grantedListeners.ToArray())
                SafeInvoke(listener, entitlement);
        }

        private void RaiseRevoked(string sku)
        {
            var entitlement = _entitlements.GetEntitlement(sku);
            foreach (var listener in _revokedListeners.ToArray())
                SafeInvoke(listener, entitlement);
        }

        private void RaisePeriodStarted(IapPeriodStarted period)
        {
            foreach (var listener in _periodListeners.ToArray())
            {
                try { listener(period); }
                catch (Exception e) { Debug.LogError($"[AMZNGoDSDK] Period listener threw: {e}"); }
            }
        }

        private static void SafeInvoke(Action<IapEntitlement> listener, IapEntitlement entitlement)
        {
            try { listener(entitlement); }
            catch (Exception e) { Debug.LogError($"[AMZNGoDSDK] Entitlement listener threw: {e}"); }
        }

        // Игровой обработчик — чужой код: его исключение не должно рвать обработку чеков,
        // применение снапшота и single-flight сверки (тот же принцип, что IAP-01 для аналитики).

        // Add*-подписчики живут отдельно от Set*-слота: Set* перезаписывает делегат целиком,
        // и подписчик, добавленный через Add*, раньше молча пропадал вместе с ним.
        private readonly List<Action<string>> _purchaseCompleteListeners = new List<Action<string>>();
        private readonly List<Action<string>> _purchaseFailedListeners = new List<Action<string>>();

        private void SafeInvokePurchaseComplete(string sku)
        {
            try { OnPurchaseComplete?.Invoke(sku); }
            catch (Exception e) { Debug.LogError($"[AMZNGoDSDK] OnPurchaseComplete handler threw: {e}"); }

            foreach (Action<string> listener in _purchaseCompleteListeners.ToArray())
            {
                try { listener(sku); }
                catch (Exception e) { Debug.LogError($"[AMZNGoDSDK] OnPurchaseComplete listener threw: {e}"); }
            }
        }

        private void SafeInvokePurchaseFailed(string sku)
        {
            try { OnPurchaseFailedCallback?.Invoke(sku); }
            catch (Exception e) { Debug.LogError($"[AMZNGoDSDK] OnPurchaseFailed handler threw: {e}"); }

            foreach (Action<string> listener in _purchaseFailedListeners.ToArray())
            {
                try { listener(sku); }
                catch (Exception e) { Debug.LogError($"[AMZNGoDSDK] OnPurchaseFailed listener threw: {e}"); }
            }
        }

        // --- Legacy-колбэки покупок (контракт сохранён) ---

        public void SetPurchaseCompleteCallback(Action<string> callback) => OnPurchaseComplete = callback;

        public void SetPurchaseFailedCallback(Action<string> callback) => OnPurchaseFailedCallback = callback;

        public void AddPurchaseCompleteCallback(Action<string> callback)
        {
            if (callback == null || _purchaseCompleteListeners.Contains(callback)) return;
            _purchaseCompleteListeners.Add(callback);
        }

        public void RemovePurchaseCompleteCallback(Action<string> callback)
        {
            if (callback == null) return;
            _purchaseCompleteListeners.Remove(callback);
        }

        public void AddPurchaseFailedCallback(Action<string> callback)
        {
            if (callback == null || _purchaseFailedListeners.Contains(callback)) return;
            _purchaseFailedListeners.Add(callback);
        }

        public void RemovePurchaseFailedCallback(Action<string> callback)
        {
            if (callback == null) return;
            _purchaseFailedListeners.Remove(callback);
        }

        #endregion
    }
}
#endif
