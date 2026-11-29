#if AMZN_IAP_ENABLED
using System.Collections.Generic;

namespace AMZNGoDSDK.Runtime
{
    /// <summary>
    /// Таймер «ответ на покупку не пришёл»: считает время ПЕРЕДНЕГО ПЛАНА с момента
    /// TryPurchase. Паузы не считаются — диалог Amazon ставит Unity на паузу, и ответ
    /// приходит сразу после возврата; настенные 90 с объявляли бы no_response каждой
    /// покупке с PIN родителя.
    ///
    /// Чистая логика: часы процесса передаются параметром. Защита двойная — явные
    /// SetPaused / SetFocused и потолок на длину кадра (первый кадр после паузы приносит
    /// всю её длительность, а порядок колбэков паузы и Update не гарантирован).
    /// </summary>
    internal sealed class IapNoResponseTimer
    {
        private sealed class Entry
        {
            public string ClickId;
            public string Sku;
            public float ForegroundSeconds;
        }

        private readonly List<Entry> _entries = new List<Entry>();
        private readonly float _limitSeconds;
        private readonly float _maxFrameSeconds;
        private bool _paused;
        private bool _unfocused;
        private bool _hasTick;
        private float _lastTickRealtime;

        public IapNoResponseTimer(
            float limitSeconds = IapHubConfig.NoResponseForegroundSeconds,
            float maxFrameSeconds = IapHubConfig.NoResponseMaxFrameSeconds)
        {
            _limitSeconds = limitSeconds;
            _maxFrameSeconds = maxFrameSeconds;
        }

        public bool HasEntries => _entries.Count > 0;

        public void Start(string clickId, string sku, float realtimeNow)
        {
            if (string.IsNullOrEmpty(clickId))
                return;

            Stop(clickId);
            if (_entries.Count == 0)
            {
                // Отсчёт кадров начинается с этого момента: простой до покупки — не её время.
                _lastTickRealtime = realtimeNow;
                _hasTick = true;
            }

            _entries.Add(new Entry { ClickId = clickId, Sku = sku });
        }

        /// <summary>Ответ пришёл (или попытка закрыта иначе). true — таймер этой попытки шёл.</summary>
        public bool Stop(string clickId)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].ClickId != clickId)
                    continue;
                _entries.RemoveAt(i);
                return true;
            }
            return false;
        }

        public void Clear() => _entries.Clear();

        /// <summary>Покупка этого SKU начата и пока без ответа и без no_response.</summary>
        public bool IsInFlight(string sku)
        {
            foreach (var entry in _entries)
                if (entry.Sku == sku)
                    return true;
            return false;
        }

        public void SetPaused(bool paused, float realtimeNow)
        {
            _paused = paused;
            _lastTickRealtime = realtimeNow;
            _hasTick = true;
        }

        public void SetFocused(bool focused, float realtimeNow)
        {
            _unfocused = !focused;
            _lastTickRealtime = realtimeNow;
            _hasTick = true;
        }

        /// <summary>
        /// Раз в кадр. Возвращает click_id попыток, у которых вышел лимит (они сняты с
        /// таймера), или null.
        /// </summary>
        public List<string> Tick(float realtimeNow)
        {
            float delta = _hasTick ? realtimeNow - _lastTickRealtime : 0f;
            _lastTickRealtime = realtimeNow;
            _hasTick = true;

            if (_paused || _unfocused || _entries.Count == 0)
                return null;

            if (delta < 0f)
                delta = 0f;
            if (delta > _maxFrameSeconds)
                delta = _maxFrameSeconds;

            List<string> expired = null;
            for (int i = 0; i < _entries.Count;)
            {
                var entry = _entries[i];
                entry.ForegroundSeconds += delta;
                if (entry.ForegroundSeconds >= _limitSeconds)
                {
                    (expired ??= new List<string>()).Add(entry.ClickId);
                    _entries.RemoveAt(i);
                    continue;
                }
                i++;
            }

            return expired;
        }
    }
}
#endif
