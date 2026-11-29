#if AMZN_IAP_ENABLED
namespace AMZNGoDSDK.Runtime
{
    /// <summary>
    /// Константы покупки мини-игр хаба: сроки жизни записей журнала попыток, окна
    /// сопоставления чека с попыткой, лимиты и таймер «ответ не пришёл».
    /// </summary>
    internal static class IapHubConfig
    {
        /// <summary>
        /// Как мост отдаёт PENDING (покупка ждёт одобрения родителя, Amazon Kids) — на
        /// устройстве НЕ проверено. true: ответ FAILED держит запись журнала в состоянии
        /// failed семь дней на случай, если это переодетый PENDING, — иначе одобрения из
        /// детских профилей ушли бы как restored без источника. Если проверка покажет, что
        /// приходит строка PENDING, — поставить false: FAILED закрывает запись сразу, и
        /// ложных approved_later от второго планшета той же семьи не будет.
        /// </summary>
        public const bool PendingArrivesAsFailed = true;

        // --- Лимиты журнала ---
        public const int MaxOpenAttemptsPerSku = 3;
        public const int MaxOpenAttempts = 20;
        public const int MaxReportedReceipts = 200;

        // --- Сроки жизни записей (от начала попытки) ---
        public const long MinuteMs = 60L * 1000L;
        public const long HourMs = 60L * MinuteMs;
        public const long DayMs = 24L * HourMs;

        public const long ShortLivedAttemptLifetimeMs = 2L * DayMs;   // clicked, started, awaiting_receipt
        public const long FailedAttemptLifetimeMs = 7L * DayMs;
        public const long PendingAttemptLifetimeMs = 30L * DayMs;

        // --- Окна сопоставления чека из сверки с попыткой (receipt.PurchaseDate против T) ---
        // PurchaseDate — время Amazon, started_ts — часы устройства: без доверенного времени
        // окна широкие (детский планшет с переведёнными часами — обычное дело).
        public const long StartedUpperTrustedMs = 60L * MinuteMs;
        public const long StartedUpperDeviceMs = 24L * HourMs;
        public const long PendingUpperMs = 30L * DayMs;
        public const long FailedUpperMs = 7L * DayMs;

        // Нижняя граница — только у попытки с owned_before (покупка снова после возврата).
        public const long LowerTrustedMs = 10L * MinuteMs;
        public const long LowerDeviceMs = 24L * HourMs;

        /// <summary>Ответа на покупку нет столько секунд ПЕРЕДНЕГО ПЛАНА — результат no_response.</summary>
        public const float NoResponseForegroundSeconds = 90f;

        /// <summary>Кадр длиннее этого таймер no_response считает паузой, а не временем на экране.</summary>
        public const float NoResponseMaxFrameSeconds = 1f;

        /// <summary>Пока есть открытые попытки — сверка на каждом фореграунде, но не чаще.</summary>
        public const float OpenAttemptsReconcileIntervalSeconds = 60f;

        /// <summary>Запись started моложе этого держит частую сверку на фореграунде.</summary>
        public const long StartedKeepsReconcilingMs = 24L * HourMs;
    }
}
#endif
