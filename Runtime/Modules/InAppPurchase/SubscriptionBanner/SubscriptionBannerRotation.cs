#if AMZN_IAP_ENABLED
using System;
using System.Collections.Generic;
using UnityEngine;

namespace AMZNGoDSDK.Runtime
{
    /// <summary>
    /// Позиции кругов баннеров подписок: какой элемент показать следующим для каждого ключа.
    /// Сохраняются между запусками — иначе игра, которая показывает один баннер за запуск,
    /// каждый раз показывала бы первый. Хранением строки занимается вызывающий код.
    /// </summary>
    internal sealed class SubscriptionBannerRotation
    {
        // Ключ круга по набору пар — сам набор; игра может собирать наборы на лету, поэтому
        // давно не использованные круги вытесняются.
        internal const int MaxEntries = 64;

        [Serializable]
        private sealed class Entry
        {
            public string Key;
            public int Next;
        }

        [Serializable]
        private sealed class Snapshot
        {
            public List<Entry> Entries = new();
        }

        // От давно использованных к недавним.
        private readonly List<Entry> _entries = new();

        internal int Count => _entries.Count;

        /// <summary>С какого элемента продолжать круг из <paramref name="count"/> элементов.</summary>
        internal int GetNext(string key, int count)
        {
            if (count <= 0)
                return 0;

            int index = IndexOf(key);
            // Состав круга мог сократиться с прошлого запуска.
            return index < 0 || _entries[index].Next < 0 ? 0 : _entries[index].Next % count;
        }

        /// <summary>Элемент показан — следующий показ продолжит с соседнего.</summary>
        internal void MarkShown(string key, int shownIndex)
        {
            int index = IndexOf(key);
            if (index >= 0)
                _entries.RemoveAt(index);
            else if (_entries.Count >= MaxEntries)
                _entries.RemoveAt(0);

            _entries.Add(new Entry { Key = key, Next = shownIndex + 1 });
        }

        internal string ToJson() => JsonUtility.ToJson(new Snapshot { Entries = _entries });

        /// <summary>Пустая или испорченная строка — все круги с начала.</summary>
        internal static SubscriptionBannerRotation FromJson(string json)
        {
            var rotation = new SubscriptionBannerRotation();
            if (string.IsNullOrEmpty(json))
                return rotation;

            Snapshot snapshot;
            try { snapshot = JsonUtility.FromJson<Snapshot>(json); }
            catch (ArgumentException) { return rotation; }

            if (snapshot?.Entries == null)
                return rotation;

            foreach (Entry entry in snapshot.Entries)
            {
                if (entry != null && !string.IsNullOrEmpty(entry.Key) && rotation._entries.Count < MaxEntries)
                    rotation._entries.Add(entry);
            }

            return rotation;
        }

        private int IndexOf(string key)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                if (string.Equals(_entries[i].Key, key, StringComparison.Ordinal))
                    return i;
            }

            return -1;
        }
    }
}
#endif
