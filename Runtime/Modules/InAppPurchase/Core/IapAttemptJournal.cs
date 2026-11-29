#if AMZN_IAP_ENABLED
using System;
using System.Collections.Generic;
using UnityEngine;

namespace AMZNGoDSDK.Runtime
{
    /// <summary>Одна попытка покупки мини-игры: один тап — один click_id — одна запись.</summary>
    [Serializable]
    internal sealed class IapAttemptRecord
    {
        public string ClickId;
        public string Sku;
        public string MiniGameId;
        public string Placement;
        public string CreativeTitle;
        public string DonorMiniGame;
        public string HubSource;
        public string HubOpenId;

        // JsonUtility не различает null и "": отдельный флаг «группа передана» сохраняет
        // разницу между «группы нет» ("") и «не передали — взять текущую» (null).
        public string AbGroup;
        public bool AbGroupSet;

        public string PriceDisplay;
        public float PriceUsdSdk;

        /// <summary>RequestId ответа TryPurchase — ключ сопоставления с ответом Amazon.</summary>
        public string RequestId;

        /// <summary>HasEverPurchased(sku) на момент тапа: покупка снова после возврата денег.</summary>
        public bool OwnedBefore;

        /// <summary>Часы устройства, мс.</summary>
        public long StartedTs;

        /// <summary>Доверенное время на момент тапа, мс; 0 — не было известно.</summary>
        public long StartedTrustedTs;

        public string State;
        public long StateTs;
    }

    [Serializable]
    internal sealed class IapAttemptRecordList
    {
        public List<IapAttemptRecord> Items = new List<IapAttemptRecord>();
    }

    [Serializable]
    internal sealed class IapReportedReceiptList
    {
        public List<string> Items = new List<string>();
    }

    /// <summary>Хранилище журнала попыток. Write обязан сразу сбрасывать на диск.</summary>
    internal interface IIapAttemptStorage
    {
        string Read(string key);
        void Write(string key, string value);
    }

    internal sealed class PlayerPrefsAttemptStorage : IIapAttemptStorage
    {
        public string Read(string key) => PlayerPrefs.GetString(key, "");

        public void Write(string key, string value)
        {
            PlayerPrefs.SetString(key, value);
            PlayerPrefs.Save();
        }
    }

    /// <summary>
    /// Журнал попыток покупки мини-игр. Amazon IAP v2 не принимает developer payload,
    /// поэтому связь «покупка ↔ click_id» хранит сам SDK — и хранит на диске: приложение
    /// могут убить на диалоге Amazon, а источник покупки потеряться не должен.
    ///
    /// Каждая запись и каждая смена состояния сохраняются сразу (не пачкой, как журнал
    /// чеков). В журнале только открытые записи: закрытая удаляется сразу.
    ///
    /// Второй список — receipt_id, по которым результат-продажа или restored уже поставлен
    /// в очередь: каждый чек даёт ровно один такой результат на установку.
    ///
    /// Чистая логика: время передаётся параметрами, хранилище — интерфейсом (тесты).
    /// </summary>
    internal sealed class IapAttemptJournal
    {
        public const string StateClicked = "clicked";
        public const string StateStarted = "started";
        public const string StatePending = "pending";
        public const string StateFailed = "failed";
        public const string StateAwaitingReceipt = "awaiting_receipt";

        private readonly IIapAttemptStorage _storage;
        private readonly List<IapAttemptRecord> _records = new List<IapAttemptRecord>();
        private readonly List<string> _reportedOrder = new List<string>();
        private readonly HashSet<string> _reported = new HashSet<string>();
        private bool _loaded;

        /// <summary>См. <see cref="IapHubConfig.PendingArrivesAsFailed"/>; поле — ради тестов обеих веток.</summary>
        public bool PendingArrivesAsFailed = IapHubConfig.PendingArrivesAsFailed;

        public IapAttemptJournal(IIapAttemptStorage storage = null)
        {
            _storage = storage ?? new PlayerPrefsAttemptStorage();
        }

        public IReadOnlyList<IapAttemptRecord> Records
        {
            get
            {
                EnsureLoaded();
                return _records;
            }
        }

        public int ReportedReceiptCount
        {
            get
            {
                EnsureLoaded();
                return _reportedOrder.Count;
            }
        }

        #region Persistence

        public void Load()
        {
            _loaded = true;
            _records.Clear();
            _reportedOrder.Clear();
            _reported.Clear();

            try
            {
                string raw = _storage.Read(IapPrefsKeys.HubAttempts);
                if (!string.IsNullOrEmpty(raw))
                {
                    var list = JsonUtility.FromJson<IapAttemptRecordList>(raw);
                    if (list?.Items != null)
                        foreach (var record in list.Items)
                            if (record != null && !string.IsNullOrEmpty(record.ClickId) && !string.IsNullOrEmpty(record.Sku)
                                && IsKnownState(record.State))
                                _records.Add(record);
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[AMZNGoDSDK] IAP attempt journal is corrupt and was dropped: {e.Message}");
                _records.Clear();
            }

            try
            {
                string raw = _storage.Read(IapPrefsKeys.HubReportedReceipts);
                if (!string.IsNullOrEmpty(raw))
                {
                    var list = JsonUtility.FromJson<IapReportedReceiptList>(raw);
                    if (list?.Items != null)
                        foreach (var id in list.Items)
                            if (!string.IsNullOrEmpty(id) && _reported.Add(id))
                                _reportedOrder.Add(id);
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[AMZNGoDSDK] IAP reported-receipt list is corrupt and was dropped: {e.Message}");
                _reportedOrder.Clear();
                _reported.Clear();
            }
        }

        private void EnsureLoaded()
        {
            if (!_loaded)
                Load();
        }

        /// <summary>Сбой хранилища не должен ломать покупку: запись остаётся в памяти.</summary>
        private void SaveRecords()
        {
            try
            {
                var list = new IapAttemptRecordList();
                list.Items.AddRange(_records);
                _storage.Write(IapPrefsKeys.HubAttempts, JsonUtility.ToJson(list));
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[AMZNGoDSDK] IAP attempt journal save failed: {e.Message}");
            }
        }

        private void SaveReported()
        {
            try
            {
                var list = new IapReportedReceiptList();
                list.Items.AddRange(_reportedOrder);
                _storage.Write(IapPrefsKeys.HubReportedReceipts, JsonUtility.ToJson(list));
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[AMZNGoDSDK] IAP reported-receipt list save failed: {e.Message}");
            }
        }

        /// <summary>Стереть журнал и список отчитанных чеков (отладочный сброс покупок).</summary>
        public void Clear()
        {
            _loaded = true;
            _records.Clear();
            _reportedOrder.Clear();
            _reported.Clear();
            SaveRecords();
            SaveReported();
        }

        private static bool IsKnownState(string state) =>
            state == StateClicked || state == StateStarted || state == StatePending
            || state == StateFailed || state == StateAwaitingReceipt;

        #endregion

        #region Records

        /// <summary>
        /// Новая запись clicked — первый шаг BuyProduct(sku, ctx), до локальных проверок.
        /// Открытых записей на SKU — не больше 3, всего — не больше 20: старейшая вытесняется.
        /// </summary>
        public IapAttemptRecord AddClicked(string sku, IapPurchaseContext ctx, bool ownedBefore,
            string miniGameId, string priceDisplay, float priceUsdSdk, long nowMs, long trustedNowMs)
        {
            EnsureLoaded();

            string clickId = ctx?.ClickId;
            if (string.IsNullOrEmpty(clickId))
                clickId = Guid.NewGuid().ToString("D");

            var record = new IapAttemptRecord
            {
                ClickId = clickId,
                Sku = sku,
                MiniGameId = !string.IsNullOrEmpty(ctx?.MiniGameId) ? ctx.MiniGameId : miniGameId,
                Placement = ctx?.Placement,
                CreativeTitle = ctx?.CreativeTitle,
                DonorMiniGame = ctx?.DonorMiniGame,
                HubSource = ctx?.HubSource,
                HubOpenId = ctx?.HubOpenId,
                AbGroup = ctx?.AbGroup,
                AbGroupSet = ctx?.AbGroup != null,
                PriceDisplay = priceDisplay,
                PriceUsdSdk = priceUsdSdk > 0f ? priceUsdSdk : 0f,
                OwnedBefore = ownedBefore,
                StartedTs = nowMs,
                StartedTrustedTs = trustedNowMs > 0 ? trustedNowMs : 0,
                State = StateClicked,
                StateTs = nowMs,
            };

            // Один тап — одна запись: повторный click_id заменяет прежнюю.
            _records.RemoveAll(r => r.ClickId == clickId);

            while (CountForSku(sku) >= IapHubConfig.MaxOpenAttemptsPerSku)
                EvictOldest(sku);
            while (_records.Count >= IapHubConfig.MaxOpenAttempts)
                EvictOldest(null);

            _records.Add(record);
            SaveRecords();
            return record;
        }

        private int CountForSku(string sku)
        {
            int count = 0;
            foreach (var record in _records)
                if (record.Sku == sku)
                    count++;
            return count;
        }

        private void EvictOldest(string sku)
        {
            IapAttemptRecord oldest = null;
            foreach (var record in _records)
            {
                if (sku != null && record.Sku != sku)
                    continue;
                if (oldest == null || record.StartedTs < oldest.StartedTs)
                    oldest = record;
            }

            if (oldest == null)
                return;

            Debug.LogWarning($"[AMZNGoDSDK] IAP attempt journal is full — evicting the oldest attempt " +
                             $"({oldest.Sku}, {oldest.State}, click {oldest.ClickId})");
            _records.Remove(oldest);
        }

        public void MarkStarted(IapAttemptRecord record, string requestId, long nowMs)
        {
            if (record == null)
                return;
            record.RequestId = requestId;
            SetState(record, StateStarted, nowMs);
        }

        public void SetState(IapAttemptRecord record, string state, long nowMs)
        {
            if (record == null)
                return;
            EnsureLoaded();
            record.State = state;
            record.StateTs = nowMs;
            if (_records.Contains(record))
                SaveRecords();
        }

        /// <summary>Закрытая запись удаляется сразу: результат в очереди, больше ничего не ждём.</summary>
        public void Close(IapAttemptRecord record)
        {
            if (record == null)
                return;
            EnsureLoaded();
            if (_records.Remove(record))
                SaveRecords();
        }

        /// <summary>
        /// Чек по SKU отчитан — остальные открытые записи этого SKU больше ничего не ждут
        /// (действующий чек Entitlement у аккаунта один). keepA/keepB остаются: текущий тап
        /// и покупка в полёте получат свой ответ сами.
        /// </summary>
        public void CloseOthers(string sku, IapAttemptRecord keepA, IapAttemptRecord keepB)
        {
            EnsureLoaded();
            int removed = _records.RemoveAll(r => r.Sku == sku && !ReferenceEquals(r, keepA) && !ReferenceEquals(r, keepB));
            if (removed > 0)
                SaveRecords();
        }

        public IapAttemptRecord FindByClickId(string clickId)
        {
            if (string.IsNullOrEmpty(clickId))
                return null;
            EnsureLoaded();
            foreach (var record in _records)
                if (record.ClickId == clickId)
                    return record;
            return null;
        }

        public bool HasOpenRecord(string sku)
        {
            if (string.IsNullOrEmpty(sku))
                return false;
            EnsureLoaded();
            foreach (var record in _records)
                if (record.Sku == sku)
                    return true;
            return false;
        }

        private IapAttemptRecord Newest(string sku, Func<IapAttemptRecord, bool> filter)
        {
            IapAttemptRecord best = null;
            foreach (var record in _records)
            {
                if (record.Sku != sku || !filter(record))
                    continue;
                // >= : при равном времени побеждает добавленная позже.
                if (best == null || record.StartedTs >= best.StartedTs)
                    best = record;
            }
            return best;
        }

        #endregion

        #region Matching

        /// <summary>
        /// Ответ на покупку → запись журнала, по порядку:
        ///  1) RequestId ответа == request_id записи;
        ///  2) SKU чека → самая свежая запись этого SKU в состоянии started / clicked;
        ///  3) SKU текущей покупки (только если ответ не чужой) → самая свежая started.
        /// На один SKU текущей покупки полагаться нельзя: лок сбрасывается через 90 с, у
        /// чужого ответа его нет, после перезапуска тоже.
        /// </summary>
        public IapAttemptRecord FindForResponse(string requestId, string receiptSku, string pendingSku, bool foreign)
        {
            EnsureLoaded();

            if (!string.IsNullOrEmpty(requestId))
                foreach (var record in _records)
                    if (record.RequestId == requestId)
                        return record;

            if (!string.IsNullOrEmpty(receiptSku))
            {
                var byReceipt = Newest(receiptSku, r => r.State == StateStarted || r.State == StateClicked);
                if (byReceipt != null)
                    return byReceipt;
            }

            if (!foreign && !string.IsNullOrEmpty(pendingSku))
                return Newest(pendingSku, r => r.State == StateStarted);

            return null;
        }

        /// <summary>
        /// Запись покупки в полёте: по RequestId, а когда его нет (editor-стаб) — самая
        /// свежая started этого SKU. Сверка её пропускает: закроет живой ответ.
        /// </summary>
        public IapAttemptRecord FindInFlight(string requestId, string sku)
        {
            EnsureLoaded();

            if (!string.IsNullOrEmpty(requestId))
            {
                foreach (var record in _records)
                    if (record.RequestId == requestId && record.State == StateStarted)
                        return record;
                return null;
            }

            return string.IsNullOrEmpty(sku) ? null : Newest(sku, r => r.State == StateStarted);
        }

        /// <summary>
        /// Чек → открытая запись этого SKU по окнам времени. T = started_trusted_ts, если он
        /// не 0, иначе started_ts. Верхняя граница PurchaseDate: started / clicked /
        /// awaiting_receipt — T + 60 мин (доверенное T) или T + 24 ч (часы устройства);
        /// pending — T + 30 дней; failed — T + 7 дней и только при PendingArrivesAsFailed.
        /// Нижняя граница — только при owned_before: T − 10 мин / T − 24 ч. Подошло
        /// несколько — самая свежая. null — ни одна не подошла.
        /// </summary>
        /// <param name="exclude">Запись текущего тапа (случай ALREADY_*): она получит already_owned.</param>
        /// <param name="inFlight">Запись покупки в полёте: её закроет живой ответ.</param>
        /// <param name="includeClicked">Записи clicked участвуют (сверка) или нет (живой ALREADY_*).</param>
        /// <param name="inFlightSkipped">Запись в полёте была среди кандидатов этого SKU.</param>
        public IapAttemptRecord MatchReceipt(string sku, long purchaseDateMs, IapAttemptRecord exclude,
            IapAttemptRecord inFlight, bool includeClicked, out bool inFlightSkipped)
        {
            EnsureLoaded();
            inFlightSkipped = false;

            IapAttemptRecord best = null;
            foreach (var record in _records)
            {
                if (record.Sku != sku || ReferenceEquals(record, exclude))
                    continue;

                if (ReferenceEquals(record, inFlight))
                {
                    inFlightSkipped = true;
                    continue;
                }

                if (!includeClicked && record.State == StateClicked)
                    continue;

                if (!Fits(record, purchaseDateMs))
                    continue;

                if (best == null || record.StartedTs >= best.StartedTs)
                    best = record;
            }

            return best;
        }

        private bool Fits(IapAttemptRecord record, long purchaseDateMs)
        {
            bool trusted = record.StartedTrustedTs != 0;
            long t = trusted ? record.StartedTrustedTs : record.StartedTs;

            long upper;
            switch (record.State)
            {
                case StateStarted:
                case StateClicked:
                case StateAwaitingReceipt:
                    upper = trusted ? IapHubConfig.StartedUpperTrustedMs : IapHubConfig.StartedUpperDeviceMs;
                    break;
                case StatePending:
                    upper = IapHubConfig.PendingUpperMs;
                    break;
                case StateFailed:
                    if (!PendingArrivesAsFailed)
                        return false;
                    upper = IapHubConfig.FailedUpperMs;
                    break;
                default:
                    return false;
            }

            if (purchaseDateMs > t + upper)
                return false;

            if (record.OwnedBefore)
            {
                long lower = trusted ? IapHubConfig.LowerTrustedMs : IapHubConfig.LowerDeviceMs;
                if (purchaseDateMs < t - lower)
                    return false;
            }

            return true;
        }

        /// <summary>approved_later для записи pending / failed, иначе success_new.</summary>
        public static bool IsApprovedLaterState(string state) =>
            state == StatePending || state == StateFailed;

        #endregion

        #region Reported receipts

        public bool IsReceiptReported(string receiptId)
        {
            EnsureLoaded();
            return !string.IsNullOrEmpty(receiptId) && _reported.Contains(receiptId);
        }

        /// <summary>Хранятся последние 200: старые вытесняются с головы.</summary>
        public void MarkReceiptReported(string receiptId)
        {
            if (string.IsNullOrEmpty(receiptId))
                return;
            EnsureLoaded();
            if (!_reported.Add(receiptId))
                return;

            _reportedOrder.Add(receiptId);
            while (_reportedOrder.Count > IapHubConfig.MaxReportedReceipts)
            {
                _reported.Remove(_reportedOrder[0]);
                _reportedOrder.RemoveAt(0);
            }

            SaveReported();
        }

        #endregion

        #region Lifetimes and queries

        private static long LifetimeMs(string state)
        {
            switch (state)
            {
                case StatePending: return IapHubConfig.PendingAttemptLifetimeMs;
                case StateFailed: return IapHubConfig.FailedAttemptLifetimeMs;
                default: return IapHubConfig.ShortLivedAttemptLifetimeMs;
            }
        }

        /// <summary>
        /// Чистка просроченных — только когда известно доверенное время (trustedNowMs > 0):
        /// запись удаляется, если срок вышел И по часам устройства, И по доверенному
        /// времени. Перевод часов вперёд не должен стереть pending. Возвращает число удалённых.
        /// </summary>
        public int PurgeExpired(long nowMs, long trustedNowMs)
        {
            if (trustedNowMs <= 0)
                return 0;

            EnsureLoaded();

            int removed = _records.RemoveAll(record =>
            {
                long lifetime = LifetimeMs(record.State);
                long trustedStart = record.StartedTrustedTs != 0 ? record.StartedTrustedTs : record.StartedTs;
                return nowMs - record.StartedTs > lifetime && trustedNowMs - trustedStart > lifetime;
            });

            if (removed > 0)
                SaveRecords();
            return removed;
        }

        /// <summary>Есть открытая запись pending этого SKU моложе maxAgeDays («ждём родителя»).</summary>
        public bool HasOpenPending(string sku, double maxAgeDays, long nowMs, long trustedNowMs)
        {
            if (string.IsNullOrEmpty(sku))
                return false;
            EnsureLoaded();

            double maxAgeMs = maxAgeDays * IapHubConfig.DayMs;
            foreach (var record in _records)
            {
                if (record.Sku != sku || record.State != StatePending)
                    continue;

                // Доверенная пара времён, когда есть обе отметки; иначе часы устройства.
                long age = record.StartedTrustedTs != 0 && trustedNowMs > 0
                    ? trustedNowMs - record.StartedTrustedTs
                    : nowMs - record.StartedTs;

                if (age < maxAgeMs)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Есть запись, ради которой сверку стоит гонять на каждом фореграунде: pending,
        /// failed (при PendingArrivesAsFailed), awaiting_receipt или started моложе 24 ч.
        /// </summary>
        public bool NeedsFrequentReconcile(long nowMs)
        {
            EnsureLoaded();
            foreach (var record in _records)
            {
                switch (record.State)
                {
                    case StatePending:
                    case StateAwaitingReceipt:
                        return true;
                    case StateFailed:
                        if (PendingArrivesAsFailed)
                            return true;
                        break;
                    case StateStarted:
                        if (nowMs - record.StartedTs < IapHubConfig.StartedKeepsReconcilingMs)
                            return true;
                        break;
                }
            }
            return false;
        }

        #endregion
    }
}
#endif
