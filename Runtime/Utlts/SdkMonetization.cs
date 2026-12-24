using System;
using UnityEngine;

namespace AMZNGoDSDK.Runtime
{
    /// <summary>
    /// Единый выключатель рекламы и подписок (параметр Firebase Remote Config, по умолчанию
    /// <c>monetization_enable</c>, см. Runtime/Modules/Firebase/MonetizationRemoteConfig.md).
    ///
    /// Состояние пишет только ядро (AmznGoDSDKCore), модули его читают сами: прямой вызов модуля
    /// в обход фасада выключатель не обходит. Живёт в базовой сборке, потому что модули рекламы и
    /// IAP не видят ни сборку Firebase, ни сборку фасада.
    ///
    /// Права уже купивших подписку выключатель не трогает: сверка с Amazon, restore и IsSubscribed
    /// работают как обычно.
    /// </summary>
    public static class SdkMonetization
    {
        private enum State
        {
            Enabled,

            // Первый запуск установки: ответа Firebase ещё не было ни разу. Реклама и баннеры
            // подписок ждут, чтобы не мелькнуть там, где они выключены.
            Pending,

            Disabled,
        }

        private static State _state = State.Enabled;

        /// <summary>Реклама и подписки разрешены. false — выключены или решения ещё нет.</summary>
        public static bool IsEnabled => _state == State.Enabled;

        /// <summary>Первый запуск, решение ещё не получено.</summary>
        public static bool IsPending => _state == State.Pending;

        /// <summary>Реклама и подписки выключены параметром Remote Config.</summary>
        public static bool IsDisabled => _state == State.Disabled;

        /// <summary>Изменился <see cref="IsEnabled"/>; аргумент — новое значение.</summary>
        public static event Action<bool> Changed;

        /// <summary>
        /// Старт SDK с включённым Remote Config: действует решение прошлого запуска, а если его
        /// нет (null) — <see cref="IsPending"/> до первого <see cref="Resolve"/>.
        /// </summary>
        internal static void Begin(bool? lastDecision)
        {
            if (lastDecision.HasValue)
                SetState(lastDecision.Value ? State.Enabled : State.Disabled);
            else
                SetState(State.Pending);
        }

        internal static void Resolve(bool enabled) => SetState(enabled ? State.Enabled : State.Disabled);

        // Internal for EditMode tests. Статика переживает выход из Play Mode, если в проекте
        // отключена перезагрузка домена.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        internal static void Reset()
        {
            _state = State.Enabled;
            Changed = null;
        }

        private static void SetState(State state)
        {
            if (_state == state)
                return;

            bool wasEnabled = IsEnabled;
            _state = state;
            Debug.Log($"[SdkMonetization] Ads and subscriptions: {state}.");

            if (wasEnabled == IsEnabled || Changed == null)
                return;

            foreach (Action<bool> listener in Changed.GetInvocationList())
            {
                // Среди слушателей есть код игры: его исключение не должно помешать остальным.
                try { listener(IsEnabled); }
                catch (Exception exception) { Debug.LogException(exception); }
            }
        }
    }
}
