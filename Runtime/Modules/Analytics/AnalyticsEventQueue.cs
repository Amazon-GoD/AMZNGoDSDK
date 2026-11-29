using System;
using System.Collections.Generic;
using UnityEngine;

namespace AMZNGoDSDK.Runtime
{
    // PlayerPrefs-ключ намеренно остаётся cp_event_queue — это исторический ключ
    // от Cross-Promo-времён. При апгрейде у клиентов очередь не теряется.
    public static class AnalyticsEventQueue
    {
        private const string QueueKey = "cp_event_queue";
        private const int MaxQueueSize = 50;
        private const int MaxBannerImpressions = 10;

        // Critical events (a mini-game purchase and the tap that started it) are never evicted by
        // ordinary ones, so a queue of nothing but critical events may grow past MaxQueueSize.
        // This is its own ceiling; a purchase result with a receipt_id is accepted even above it.
        private const int MaxCriticalQueueSize = 200;

        // Internal for EditMode tests: an in-memory store instead of PlayerPrefs.
        private static bool _useMemoryStore;
        private static string _memoryStore;

        private static readonly object _lock = new object();

        public static void Enqueue(string jsonBody)
        {
            TryEnqueue(jsonBody);
        }

        /// <summary>
        /// Persists the event unless a banner impression would displace a regular event, or the
        /// queue holds <see cref="MaxCriticalQueueSize"/> critical events that outrank it. A purchase
        /// result with a receipt_id is always accepted.
        /// </summary>
        public static bool TryEnqueue(string jsonBody)
        {
            lock (_lock)
            {
                var events = LoadQueue();
                bool added = AddWithCapacity(events, jsonBody, out _);
                SaveQueueUnlocked(events);
                return added;
            }
        }

        /// <summary>
        /// Persists several events with a single PlayerPrefs write. Sealed banner batches use it so
        /// that removing them from the pending-batch store and queuing them land in the same save.
        /// Returns how many were queued (a banner event is refused when regular events fill the queue).
        /// </summary>
        public static int TryEnqueueAll(List<string> jsonBodies) => TryEnqueueAll(jsonBodies, out _);

        /// <summary>
        /// Same, and reports through <paramref name="evicted"/> how many events already in the queue
        /// were dropped to make room (the oldest banner event first, see the capacity rules below).
        /// A caller that sizes its batch with <see cref="GetBannerBudget"/> never causes an eviction.
        /// </summary>
        public static int TryEnqueueAll(List<string> jsonBodies, out int evicted)
        {
            evicted = 0;
            if (jsonBodies == null || jsonBodies.Count == 0)
                return 0;

            lock (_lock)
            {
                var events = LoadQueue();
                int added = 0;
                foreach (string json in jsonBodies)
                {
                    if (AddWithCapacity(events, json, out bool dropped))
                        added++;
                    if (dropped)
                        evicted++;
                }

                SaveQueueUnlocked(events);
                return added;
            }
        }

        /// <summary>
        /// Banner events (CP and MAX banner impressions) waiting in the queue, and how many more can
        /// be added without evicting anything: the 10-slot banner budget and the 50-event total both
        /// have to have room. A queued banner event is one not yet confirmed by the backend — sent
        /// and in flight, or kept after a transient failure.
        /// </summary>
        public static void GetBannerBudget(out int queuedBannerEvents, out int freeBannerSlots)
        {
            lock (_lock)
            {
                var events = LoadQueue();
                int banner = 0;
                foreach (string json in events)
                {
                    if (IsBannerImpression(json))
                        banner++;
                }

                queuedBannerEvents = banner;
                freeBannerSlots = Math.Max(0, Math.Min(MaxBannerImpressions - banner, MaxQueueSize - events.Count));
            }
        }

        /// <summary>
        /// A critical event: cp_iap_purchase_start, cp_iap_purchase_result, or cp_click with
        /// "mode":"iap". Such events are not evicted by ordinary ones, are retried every minute
        /// and stay queued while the backend is not configured.
        /// </summary>
        public static bool IsCritical(string json) => IsCriticalKind(Classify(json));

        /// <summary>Whether a critical event is waiting in the queue.</summary>
        public static bool HasCriticalEvents()
        {
            lock (_lock)
            {
                foreach (string json in LoadQueue())
                {
                    if (IsCriticalKind(Classify(json)))
                        return true;
                }

                return false;
            }
        }

        // Internal for EditMode tests: keeps the queue in memory, so a test never touches PlayerPrefs.
        internal static void UseMemoryStoreForTests(bool enable)
        {
            lock (_lock)
            {
                _useMemoryStore = enable;
                _memoryStore = null;
            }
        }

        /// <summary>Updates an event still waiting in the queue without re-enqueuing a delivered event.</summary>
        public static bool ReplaceExact(string originalJson, string replacementJson)
        {
            if (string.IsNullOrEmpty(originalJson) || string.IsNullOrEmpty(replacementJson))
                return false;

            lock (_lock)
            {
                var events = LoadQueue();
                int index = events.IndexOf(originalJson);
                if (index < 0)
                    return false;

                events[index] = replacementJson;
                SaveQueueUnlocked(events);
                return true;
            }
        }

        /// <summary>Atomically reads and clears the queue.</summary>
        public static List<string> DequeueAll()
        {
            lock (_lock)
            {
                var events = LoadQueue();
                if (events.Count > 0)
                    DeleteRaw();
                return events;
            }
        }

        /// <summary>Reads a snapshot of the queue WITHOUT clearing it. Callers remove each
        /// event individually (<see cref="Remove"/> / <see cref="RemoveExact"/>) only after it is
        /// confirmed delivered, so a crash mid-flush never loses the whole batch.</summary>
        public static List<string> Peek()
        {
            lock (_lock)
            {
                return LoadQueue();
            }
        }

        /// <summary>Checks whether a snapshot entry is still queued and has not been replaced.</summary>
        public static bool ContainsExact(string json)
        {
            lock (_lock)
            {
                return LoadQueue().Contains(json);
            }
        }

        /// <summary>Removes every queued event whose JSON carries the given <c>event_id</c>.</summary>
        public static void Remove(string eventId)
        {
            if (string.IsNullOrEmpty(eventId)) return;

            string needle = "\"event_id\":\"" + eventId + "\"";
            lock (_lock)
            {
                var events = LoadQueue();
                int removed = events.RemoveAll(e => e != null && e.Contains(needle));
                if (removed > 0)
                    SaveQueueUnlocked(events);
            }
        }

        /// <summary>Removes the first queued event exactly equal to <paramref name="json"/>.
        /// Fallback for legacy entries that predate <c>event_id</c>.</summary>
        public static void RemoveExact(string json)
        {
            if (string.IsNullOrEmpty(json)) return;

            lock (_lock)
            {
                var events = LoadQueue();
                int idx = events.IndexOf(json);
                if (idx >= 0)
                {
                    events.RemoveAt(idx);
                    SaveQueueUnlocked(events);
                }
            }
        }

        public static void SaveQueue(List<string> events)
        {
            lock (_lock)
            {
                SaveQueueUnlocked(events);
            }
        }

        /// <summary>Atomically prepends events back to the front of the queue (used to restore unsent events after a flush).</summary>
        public static void Requeue(List<string> events)
        {
            if (events == null || events.Count == 0) return;

            lock (_lock)
            {
                var current = LoadQueue();
                var merged = new List<string>(events.Count + current.Count);
                merged.AddRange(events);
                merged.AddRange(current);

                SaveQueueUnlocked(merged);
            }
        }

        private static void SaveQueueUnlocked(List<string> events)
        {
            if (events == null || events.Count == 0)
            {
                DeleteRaw();
                return;
            }

            var wrapper = new QueueWrapper { Items = ApplyCapacity(events) };
            WriteRaw(JsonUtility.ToJson(wrapper));
        }

        private static List<string> LoadQueue()
        {
            var raw = ReadRaw();
            if (string.IsNullOrEmpty(raw))
                return new List<string>();

            try
            {
                var wrapper = JsonUtility.FromJson<QueueWrapper>(raw);
                return ApplyCapacity(wrapper?.Items);
            }
            catch
            {
                return new List<string>();
            }
        }

        private static string ReadRaw()
        {
            if (_useMemoryStore)
                return _memoryStore;
            return PlayerPrefs.HasKey(QueueKey) ? PlayerPrefs.GetString(QueueKey, "") : null;
        }

        private static void WriteRaw(string raw)
        {
            if (_useMemoryStore)
            {
                _memoryStore = raw;
                return;
            }

            PlayerPrefs.SetString(QueueKey, raw);
            PlayerPrefs.Save();
        }

        private static void DeleteRaw()
        {
            if (_useMemoryStore)
            {
                _memoryStore = null;
                return;
            }

            PlayerPrefs.DeleteKey(QueueKey);
            PlayerPrefs.Save();
        }

        // Internal for EditMode tests.
        internal static List<string> ApplyCapacity(List<string> events)
        {
            var bounded = new List<string>();
            if (events == null)
                return bounded;

            // Every event is classified once: the queue may hold up to MaxCriticalQueueSize events
            // (and a few more results with a receipt), and it is loaded on every operation.
            var kinds = new List<EventKind>(events.Count);
            int bannerCount = 0;
            foreach (string json in events)
            {
                EventKind kind = Classify(json);
                kinds.Add(kind);
                if (kind == EventKind.Banner)
                    bannerCount++;
            }

            if (events.Count <= MaxQueueSize && bannerCount <= MaxBannerImpressions)
                return new List<string>(events);

            // A queue above MaxQueueSize is legal while it is made of critical events. Replaying it
            // through the same rules keeps such a queue as it is and trims anything else.
            var boundedKinds = new List<EventKind>(events.Count);
            for (int i = 0; i < events.Count; i++)
                AddWithCapacity(bounded, boundedKinds, events[i], kinds[i], out _);
            return bounded;
        }

        /// <param name="evicted">true when a queued event was dropped to make room.</param>
        // Internal for EditMode tests.
        internal static bool AddWithCapacity(List<string> events, string json, out bool evicted)
        {
            var kinds = new List<EventKind>(events.Count);
            foreach (string queued in events)
                kinds.Add(Classify(queued));

            return AddWithCapacity(events, kinds, json, Classify(json), out evicted);
        }

        // kinds runs parallel to events and is kept in step with it.
        private static bool AddWithCapacity(List<string> events, List<EventKind> kinds, string json, EventKind kind,
            out bool evicted)
        {
            evicted = false;
            bool isBannerImpression = kind == EventKind.Banner;
            int firstBanner = -1;
            int bannerCount = 0;
            int firstRegular = -1;
            for (int i = 0; i < kinds.Count; i++)
            {
                if (kinds[i] == EventKind.Regular)
                {
                    if (firstRegular < 0)
                        firstRegular = i;
                    continue;
                }

                if (kinds[i] != EventKind.Banner)
                    continue;

                if (firstBanner < 0)
                    firstBanner = i;
                bannerCount++;
            }

            // Only the frequent banner streams have lower priority: CP banner impressions and
            // MAX banner mediation impressions (since 1.0.9 both arrive batched with "n").
            // Legacy, malformed and unknown payloads keep the regular budget, as do clicks,
            // full-screen revenue and identity events.
            if (isBannerImpression && bannerCount >= MaxBannerImpressions)
            {
                RemoveAt(events, kinds, firstBanner);
                evicted = true;
                Debug.LogWarning("[Analytics] Banner impression budget full, dropping oldest banner impression");
            }
            else if (events.Count >= MaxQueueSize)
            {
                if (firstBanner >= 0)
                {
                    RemoveAt(events, kinds, firstBanner);
                    evicted = true;
                    Debug.LogWarning("[Analytics] Event queue full, dropping oldest banner impression");
                }
                else if (isBannerImpression)
                {
                    Debug.LogWarning("[Analytics] Event queue full of regular events, banner impression not queued");
                    return false;
                }
                else if (firstRegular >= 0)
                {
                    // Critical events are skipped: the oldest ordinary event goes, whatever arrives.
                    RemoveAt(events, kinds, firstRegular);
                    evicted = true;
                    Debug.LogWarning("[Analytics] Event queue full of regular events, dropping oldest regular event");
                }
                else if (events.Count >= MaxCriticalQueueSize)
                {
                    // Nothing but critical events, and their own ceiling is reached.
                    if (!IsCriticalKind(kind))
                    {
                        Debug.LogWarning("[Analytics] Event queue full of critical events, regular event not queued");
                        return false;
                    }

                    int victim = FindCriticalVictim(kinds);
                    if (victim >= 0)
                    {
                        Debug.LogError("[Analytics] Event queue full of critical events (" + events.Count +
                                       "), dropping the oldest " + DescribeKind(kinds[victim]) + ": " + events[victim]);
                        RemoveAt(events, kinds, victim);
                        evicted = true;
                    }
                    else if (kind != EventKind.ResultWithReceipt)
                    {
                        // Only results with a receipt are left, and those are never evicted.
                        Debug.LogError("[Analytics] Event queue full of purchase results with a receipt (" + events.Count +
                                       "), " + DescribeKind(kind) + " not queued: " + json);
                        return false;
                    }
                    // else: a result with a receipt is accepted above the ceiling.
                }
                // else: nothing but critical events below their ceiling, the queue grows past MaxQueueSize.
            }

            events.Add(json);
            kinds.Add(kind);
            return true;
        }

        private static void RemoveAt(List<string> events, List<EventKind> kinds, int index)
        {
            events.RemoveAt(index);
            kinds.RemoveAt(index);
        }

        /// <summary>
        /// Which critical event gives way at the ceiling: the oldest IAP click, then the oldest
        /// purchase start, then the oldest result without a receipt. -1: only results with a receipt.
        /// </summary>
        private static int FindCriticalVictim(List<EventKind> kinds)
        {
            int click = -1;
            int start = -1;
            int result = -1;
            for (int i = 0; i < kinds.Count; i++)
            {
                switch (kinds[i])
                {
                    case EventKind.IapClick:
                        if (click < 0) click = i;
                        break;
                    case EventKind.PurchaseStart:
                        if (start < 0) start = i;
                        break;
                    case EventKind.ResultWithoutReceipt:
                        if (result < 0) result = i;
                        break;
                }
            }

            if (click >= 0)
                return click;
            return start >= 0 ? start : result;
        }

        private static bool IsCriticalKind(EventKind kind) =>
            kind != EventKind.Regular && kind != EventKind.Banner;

        private static string DescribeKind(EventKind kind)
        {
            switch (kind)
            {
                case EventKind.IapClick: return "cp_click (iap)";
                case EventKind.PurchaseStart: return "cp_iap_purchase_start";
                case EventKind.ResultWithoutReceipt: return "cp_iap_purchase_result without a receipt";
                case EventKind.ResultWithReceipt: return "cp_iap_purchase_result with a receipt";
                case EventKind.Banner: return "banner impression";
                default: return "regular event";
            }
        }

        private static bool IsBannerImpression(string json) => Classify(json) == EventKind.Banner;

        private static EventKind Classify(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return EventKind.Regular;

            try
            {
                var envelope = JsonUtility.FromJson<EventEnvelope>(json);
                if (envelope == null)
                    return EventKind.Regular;

                switch (envelope.event_name)
                {
                    case "cp_impression":
                    case "mediation_impression":
                        return envelope.placement == "banner" ? EventKind.Banner : EventKind.Regular;
                    case "cp_click":
                        return envelope.mode == "iap" ? EventKind.IapClick : EventKind.Regular;
                    case "cp_iap_purchase_start":
                        return EventKind.PurchaseStart;
                    case "cp_iap_purchase_result":
                        return string.IsNullOrEmpty(envelope.receipt_id)
                            ? EventKind.ResultWithoutReceipt
                            : EventKind.ResultWithReceipt;
                    default:
                        return EventKind.Regular;
                }
            }
            catch
            {
                return EventKind.Regular;
            }
        }

        private enum EventKind
        {
            Regular,
            Banner,
            IapClick,
            PurchaseStart,
            ResultWithoutReceipt,
            ResultWithReceipt,
        }

        [Serializable]
        private class EventEnvelope
        {
            public string event_name;
            public string placement;
            public string mode;
            public string receipt_id;
        }

        [Serializable]
        private class QueueWrapper
        {
            public List<string> Items = new();
        }
    }
}
