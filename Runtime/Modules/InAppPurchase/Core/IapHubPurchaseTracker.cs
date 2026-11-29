#if AMZN_IAP_ENABLED
using System;
using UnityEngine;

namespace AMZNGoDSDK.Runtime
{
    /// <summary>
    /// Исходы покупок мини-игр хаба: что отправить в cp_iap_purchase_start / _result, как
    /// продвинуть запись журнала попыток и что сообщить слушателям. Вызывается из
    /// InAppPurchaseModule на каждом выходе покупки и на каждом чеке сверки.
    ///
    /// Порядок записи результата:
    ///  1) собрать событие;
    ///  2) синхронно поставить его в очередь аналитики (SendResult → bool);
    ///  3) только после true: receipt_id в список отчитанных, запись журнала закрыть или
    ///     продвинуть;
    ///  4) затем слушатели.
    /// Результат с чеком (success_new / approved_later / restored), не принятый очередью,
    /// не трогает ни список, ни запись, ни слушателей: следующая сверка повторит его
    /// целиком. Результат без такого чека (blocked, pending, failed, no_response, error,
    /// already_owned) повторить нечем — запись и слушатели продвигаются в любом случае,
    /// иначе UI игры повис бы из-за строки аналитики.
    ///
    /// Чистая логика без Unity-стора: время, каталог и отправка — делегаты (тесты).
    /// </summary>
    internal sealed class IapHubPurchaseTracker
    {
        public const string DeliveryLive = "live";
        public const string DeliveryReconcile = "reconcile";

        private readonly IapAttemptJournal _journal;

        /// <summary>Часы устройства, мс.</summary>
        public Func<long> DeviceNowMs = () => 0;

        /// <summary>Доверенное время, мс; 0 — неизвестно.</summary>
        public Func<long> TrustedNowMs = () => 0;

        /// <summary>SKU → MiniGameId из каталога сборки или null, если SKU — не мини-игра.</summary>
        public Func<string, string> ResolveMiniGameId = sku => null;

        public Func<string, string> ResolvePriceDisplay = sku => null;
        public Func<string, float> ResolvePriceUsd = sku => 0f;
        public Func<string> AppstoreSdkMode = () => "unknown";

        /// <summary>cp_iap_purchase_start; true — событие в очереди.</summary>
        public Func<IapPurchaseEventData, bool> SendStart = data => true;

        /// <summary>cp_iap_purchase_result; true — событие в очереди.</summary>
        public Func<IapPurchaseEventData, bool> SendResult = data => true;

        /// <summary>Исход для слушателей модуля — после записи журнала.</summary>
        public Action<IapPurchaseOutcome> Outcome;

        public IapHubPurchaseTracker(IapAttemptJournal journal)
        {
            _journal = journal;
        }

        public IapAttemptJournal Journal => _journal;

        /// <summary>SKU участвует в событиях хаба: мини-игра из каталога или SKU открытой записи.</summary>
        public bool IsTracked(string sku) =>
            !string.IsNullOrEmpty(sku) && (ResolveMiniGameId(sku) != null || _journal.HasOpenRecord(sku));

        #region Attempt

        /// <summary>Первый шаг BuyProduct(sku, ctx): запись clicked, до локальных проверок.</summary>
        public IapAttemptRecord Begin(string sku, IapPurchaseContext ctx, bool ownedBefore)
        {
            return _journal.AddClicked(sku, ctx, ownedBefore, ResolveMiniGameId(sku),
                ResolvePriceDisplay(sku), ResolvePriceUsd(sku), DeviceNowMs(), TrustedNowMs());
        }

        /// <summary>Локальная блокировка: вызов в Amazon не ушёл. Закрывается только своя запись.</summary>
        public void Blocked(IapAttemptRecord record, string reason)
        {
            if (record == null)
                return;
            Report(record, record.Sku, MiniGamePurchaseOutcome.Blocked, DeliveryLive, null, null, reason,
                null, 0, null, nextState: null);
        }

        /// <summary>TryPurchase прошёл: запись started + request_id, затем cp_iap_purchase_start.</summary>
        public void Started(IapAttemptRecord record, string requestId)
        {
            if (record == null)
                return;

            _journal.MarkStarted(record, requestId, DeviceNowMs());

            var data = BuildEvent(record, record.Sku);
            SafeSend(SendStart, data, "cp_iap_purchase_start");
        }

        /// <summary>
        /// 90 с переднего плана без ответа. Не терминальный: запись остаётся started, поздний
        /// живой ответ или чек из сверки дадут обычный результат с тем же click_id.
        /// false — попытка уже разрешилась, сообщать нечего.
        /// </summary>
        public bool NoResponse(string clickId)
        {
            var record = _journal.FindByClickId(clickId);
            if (record == null || record.State != IapAttemptJournal.StateStarted)
                return false;

            Report(record, record.Sku, MiniGamePurchaseOutcome.NoResponse, DeliveryLive, null, null, null,
                null, 0, null, nextState: null, keepState: true);
            return true;
        }

        #endregion

        #region Live response

        public IapAttemptRecord FindForResponse(string requestId, string receiptSku, string pendingSku, bool foreign) =>
            _journal.FindForResponse(requestId, receiptSku, pendingSku, foreign);

        /// <summary>
        /// Ответ без чека. Не сопоставленный ни с одной записью — не наша попытка
        /// мини-игры: события нет.
        /// </summary>
        public void LiveWithoutReceipt(IapAttemptRecord record, string status)
        {
            if (record == null)
                return;

            switch (status)
            {
                case "ALREADY_PURCHASED":
                case "ALREADY_ENTITLED":
                    // Открытые записи этого SKU не трогаем — их закроет сверка.
                    Report(record, record.Sku, MiniGamePurchaseOutcome.AlreadyOwned, DeliveryLive, null, status, null,
                        null, 0, null, nextState: null);
                    break;

                case "SUCCESSFUL":
                    // Деньги могли списаться: чек ждём в истории, запись не закрываем.
                    Report(record, record.Sku, MiniGamePurchaseOutcome.Error, DeliveryLive, null, status, "no_receipt",
                        null, 0, null, nextState: IapAttemptJournal.StateAwaitingReceipt);
                    break;

                case "PENDING":
                    Report(record, record.Sku, MiniGamePurchaseOutcome.Pending, DeliveryLive, null, status, null,
                        null, 0, null, nextState: IapAttemptJournal.StatePending);
                    break;

                case "FAILED":
                    // Пока не проверено, как мост отдаёт PENDING, FAILED держит запись: это
                    // может быть переодетый PENDING (см. IapHubConfig.PendingArrivesAsFailed).
                    Report(record, record.Sku, MiniGamePurchaseOutcome.FailedOrCancelled, DeliveryLive, null, status, null,
                        null, 0, null,
                        nextState: _journal.PendingArrivesAsFailed ? IapAttemptJournal.StateFailed : null);
                    break;

                case "INVALID_SKU":
                    Report(record, record.Sku, MiniGamePurchaseOutcome.InvalidSku, DeliveryLive, null, status, null,
                        null, 0, null, nextState: null);
                    break;

                case "NOT_SUPPORTED":
                    Report(record, record.Sku, MiniGamePurchaseOutcome.NotSupported, DeliveryLive, null, status, null,
                        null, 0, null, nextState: null);
                    break;

                default:
                    Report(record, record.Sku, MiniGamePurchaseOutcome.Error, DeliveryLive, null, status, "unknown_status",
                        null, 0, null, nextState: null);
                    break;
            }
        }

        /// <summary>
        /// Чек пришёл, но не выдан: reason exception (исключение при обработке) или
        /// receipt_not_processed. Чек вернётся в сверке — запись ждёт его (awaiting_receipt).
        /// </summary>
        public void LiveError(IapAttemptRecord record, string status, string reason)
        {
            if (record == null)
                return;
            Report(record, record.Sku, MiniGamePurchaseOutcome.Error, DeliveryLive, null, status, reason,
                null, 0, null, nextState: IapAttemptJournal.StateAwaitingReceipt);
        }

        /// <summary>
        /// Живой чек выдан. SUCCESSFUL → success_new (по записи или без click_id, если игра
        /// звала обычный BuyProduct). ALREADY_* → сначала смотрим сам чек: не отчитан и
        /// подходит к ДРУГОЙ открытой записи этого SKU — результат по той записи
        /// (approved_later для pending / failed, иначе success_new) с её click_id; не отчитан
        /// и другой записи нет — restored; затем already_owned по текущему тапу.
        /// </summary>
        public void LiveReceipt(IapAttemptRecord record, string sku, string status, string receiptId,
            long purchaseDateMs, string amazonUserId)
        {
            if (record == null && !IsTracked(sku))
                return;

            bool already = status == "ALREADY_PURCHASED" || status == "ALREADY_ENTITLED";

            if (!already)
            {
                if (_journal.IsReceiptReported(receiptId))
                {
                    // Сверка успела отчитаться по этому чеку раньше живого ответа: второй
                    // результат открыл бы хаб дважды. Запись больше ничего не ждёт.
                    _journal.Close(record);
                    return;
                }

                Report(record, sku, MiniGamePurchaseOutcome.SuccessNew, DeliveryLive, null, status, null,
                    receiptId, purchaseDateMs, amazonUserId, nextState: null);
                return;
            }

            if (!_journal.IsReceiptReported(receiptId))
            {
                var other = _journal.MatchReceipt(sku, purchaseDateMs, exclude: record, inFlight: null,
                    includeClicked: false, out _);

                if (other != null)
                {
                    string matchedState = other.State;
                    Report(other, sku,
                        IapAttemptJournal.IsApprovedLaterState(matchedState)
                            ? MiniGamePurchaseOutcome.ApprovedLater
                            : MiniGamePurchaseOutcome.SuccessNew,
                        DeliveryLive, matchedState, status, null, receiptId, purchaseDateMs, amazonUserId,
                        nextState: null, keepOpen: record);
                }
                else
                {
                    // Чек куплен на другом устройстве того же аккаунта.
                    Report(null, sku, MiniGamePurchaseOutcome.Restored, DeliveryLive, null, status, null,
                        receiptId, purchaseDateMs, null, nextState: null, keepOpen: record);
                }
            }

            // already_owned — исход текущего тапа: список отчитанных чеков не проверяет и не пополняет.
            Report(record, sku, MiniGamePurchaseOutcome.AlreadyOwned, DeliveryLive, null, status, null,
                receiptId, purchaseDateMs, null, nextState: null);
        }

        #endregion

        #region Reconcile

        /// <summary>
        /// Действующий чек из полной сверки (CancelDate == 0 проверяет вызывающий). Не
        /// отчитан и SKU наш → результат по подходящей открытой записи (success_new /
        /// approved_later с её click_id и matched_state) или restored без click_id.
        /// inFlight — запись покупки в полёте: её закроет живой ответ, и пока она в полёте,
        /// чек её SKU без другой подходящей записи не трогаем вовсе.
        /// </summary>
        public void ReconcileReceipt(string sku, string receiptId, long purchaseDateMs, string amazonUserId,
            IapAttemptRecord inFlight)
        {
            if (string.IsNullOrEmpty(sku) || string.IsNullOrEmpty(receiptId))
                return;
            if (_journal.IsReceiptReported(receiptId) || !IsTracked(sku))
                return;

            var record = _journal.MatchReceipt(sku, purchaseDateMs, exclude: null, inFlight: inFlight,
                includeClicked: true, out bool inFlightSkipped);

            if (record != null)
            {
                string matchedState = record.State;
                Report(record, sku,
                    IapAttemptJournal.IsApprovedLaterState(matchedState)
                        ? MiniGamePurchaseOutcome.ApprovedLater
                        : MiniGamePurchaseOutcome.SuccessNew,
                    DeliveryReconcile, matchedState, null, null, receiptId, purchaseDateMs, amazonUserId,
                    nextState: null, keepOpen: inFlight);
                return;
            }

            if (inFlightSkipped)
                return;

            Report(null, sku, MiniGamePurchaseOutcome.Restored, DeliveryReconcile, null, null, null,
                receiptId, purchaseDateMs, null, nextState: null, keepOpen: inFlight);
        }

        #endregion

        #region Debug purchases

        /// <summary>
        /// Исход отладочной покупки (без Amazon): запись закрывается всегда, даже если
        /// очередь аналитики событие не приняла, — повторить его некому.
        /// </summary>
        public void DebugResult(IapAttemptRecord record, string sku, MiniGamePurchaseOutcome result,
            string status, string receiptId, long purchaseDateMs)
        {
            Report(record, sku, result, DeliveryLive, null, status, null, receiptId, purchaseDateMs, null,
                nextState: null, force: true);
        }

        #endregion

        #region Reporting

        private static bool IsReceiptResult(MiniGamePurchaseOutcome result) =>
            result == MiniGamePurchaseOutcome.SuccessNew
            || result == MiniGamePurchaseOutcome.ApprovedLater
            || result == MiniGamePurchaseOutcome.Restored;

        public static string ResultName(MiniGamePurchaseOutcome result)
        {
            switch (result)
            {
                case MiniGamePurchaseOutcome.SuccessNew: return "success_new";
                case MiniGamePurchaseOutcome.AlreadyOwned: return "already_owned";
                case MiniGamePurchaseOutcome.Pending: return "pending";
                case MiniGamePurchaseOutcome.ApprovedLater: return "approved_later";
                case MiniGamePurchaseOutcome.Restored: return "restored";
                case MiniGamePurchaseOutcome.FailedOrCancelled: return "failed_or_cancelled";
                case MiniGamePurchaseOutcome.InvalidSku: return "invalid_sku";
                case MiniGamePurchaseOutcome.NotSupported: return "not_supported";
                case MiniGamePurchaseOutcome.Blocked: return "blocked";
                case MiniGamePurchaseOutcome.NoResponse: return "no_response";
                default: return "error";
            }
        }

        private static string NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;

        /// <summary>Общие поля start и result: источник попытки — снимок из журнала.</summary>
        private IapPurchaseEventData BuildEvent(IapAttemptRecord record, string sku)
        {
            sku = NullIfEmpty(sku) ?? record?.Sku;

            var data = new IapPurchaseEventData
            {
                Sku = sku,
                AppstoreSdkMode = NullIfEmpty(AppstoreSdkMode()) ?? "unknown",
            };

            if (record != null)
            {
                data.ClickId = NullIfEmpty(record.ClickId);
                data.MiniGameId = NullIfEmpty(record.MiniGameId) ?? ResolveMiniGameId(sku);
                data.Placement = NullIfEmpty(record.Placement);
                data.CreativeTitle = NullIfEmpty(record.CreativeTitle);
                data.DonorMiniGame = NullIfEmpty(record.DonorMiniGame);
                data.HubSource = NullIfEmpty(record.HubSource);
                data.HubOpenId = NullIfEmpty(record.HubOpenId);
                data.PriceDisplay = NullIfEmpty(record.PriceDisplay) ?? NullIfEmpty(ResolvePriceDisplay(sku));
                data.PriceUsdSdk = record.PriceUsdSdk > 0f ? record.PriceUsdSdk : ResolvePriceUsd(sku);
                data.RequestId = NullIfEmpty(record.RequestId);
                data.AttemptTsMs = record.StartedTs;

                // Группа на момент тапа; null — «не передали», аналитика возьмёт текущую.
                data.AbGroup = record.AbGroupSet ? (record.AbGroup ?? "") : null;
            }
            else
            {
                data.MiniGameId = ResolveMiniGameId(sku);
                data.PriceDisplay = NullIfEmpty(ResolvePriceDisplay(sku));
                data.PriceUsdSdk = ResolvePriceUsd(sku);
                data.AbGroup = null;   // результат без записи — текущая группа
            }

            return data;
        }

        private static IapPurchaseContext ToContext(IapAttemptRecord record)
        {
            return new IapPurchaseContext
            {
                ClickId = NullIfEmpty(record.ClickId),
                MiniGameId = NullIfEmpty(record.MiniGameId),
                Placement = NullIfEmpty(record.Placement),
                CreativeTitle = NullIfEmpty(record.CreativeTitle),
                DonorMiniGame = NullIfEmpty(record.DonorMiniGame),
                HubSource = NullIfEmpty(record.HubSource),
                HubOpenId = NullIfEmpty(record.HubOpenId),
                AbGroup = record.AbGroupSet ? (record.AbGroup ?? "") : null,
            };
        }

        private static bool SafeSend(Func<IapPurchaseEventData, bool> send, IapPurchaseEventData data, string eventName)
        {
            try
            {
                return send == null || send(data);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[AMZNGoDSDK] {eventName} report failed: {e.Message}");
                return false;
            }
        }

        /// <param name="nextState">Новое состояние записи; null — закрыть.</param>
        /// <param name="keepState">Запись не трогать (no_response).</param>
        /// <param name="force">Продвигать запись и слушателей, даже если очередь событие не приняла.</param>
        /// <param name="keepOpen">Запись этого SKU, которую чистка «чек отчитан» не закрывает.</param>
        private bool Report(IapAttemptRecord record, string sku, MiniGamePurchaseOutcome result, string delivery,
            string matchedState, string amazonStatus, string reason, string receiptId, long purchaseDateMs,
            string amazonUserId, string nextState, bool keepState = false, bool force = false,
            IapAttemptRecord keepOpen = null)
        {
            bool receiptResult = IsReceiptResult(result);
            receiptId = NullIfEmpty(receiptId);

            // 1. Событие.
            var data = BuildEvent(record, sku);
            data.Result = ResultName(result);
            data.Delivery = delivery;
            data.MatchedState = matchedState;
            data.ReceiptId = receiptId;
            data.PurchaseDateMs = receiptId != null && purchaseDateMs > 0 ? purchaseDateMs : 0;
            data.AmazonStatus = NullIfEmpty(amazonStatus);
            data.Reason = reason;

            // Постоянный id аккаунта (в том числе детского) без нужды не собираем: только у
            // продажи с чеком.
            data.AmazonUserId = receiptId != null
                                && (result == MiniGamePurchaseOutcome.SuccessNew || result == MiniGamePurchaseOutcome.ApprovedLater)
                ? NullIfEmpty(amazonUserId)
                : null;

            // 2. Очередь.
            bool queued = SafeSend(SendResult, data, "cp_iap_purchase_result");
            if (!queued)
            {
                if (receiptResult && !force)
                {
                    Debug.LogWarning($"[AMZNGoDSDK] cp_iap_purchase_result ({data.Result}) for {data.Sku} was not queued — " +
                                     "the attempt stays open, the next reconciliation repeats it");
                    return false;
                }

                Debug.LogWarning($"[AMZNGoDSDK] cp_iap_purchase_result ({data.Result}) for {data.Sku} was not queued — event lost");
            }

            // 3. Журнал.
            if (receiptResult && receiptId != null)
                _journal.MarkReceiptReported(receiptId);

            // Контекст снимается до закрытия записи; у restored его нет по определению.
            var context = record != null && result != MiniGamePurchaseOutcome.Restored ? ToContext(record) : null;

            if (record != null && !keepState)
            {
                if (nextState == null)
                    _journal.Close(record);
                else
                    _journal.SetState(record, nextState, DeviceNowMs());
            }

            if (receiptResult)
                _journal.CloseOthers(data.Sku, keepState ? record : null, keepOpen);

            // 4. Слушатели.
            var outcome = new IapPurchaseOutcome
            {
                Sku = data.Sku,
                Result = result,
                AmazonStatus = data.AmazonStatus,
                Reason = reason,
                ReceiptId = receiptId,
                Delivery = delivery,
                MatchedState = matchedState,
                Context = context,
            };

            try
            {
                Outcome?.Invoke(outcome);
            }
            catch (Exception e)
            {
                Debug.LogError($"[AMZNGoDSDK] Purchase result handler threw: {e}");
            }

            return true;
        }

        #endregion
    }
}
#endif
