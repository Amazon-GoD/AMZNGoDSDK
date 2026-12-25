#if AMZN_IAP_ENABLED
using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace AMZNGoDSDK.Runtime
{
    /// <summary>
    /// Баннер подписки (<c>AmznGoDSDKCore.ShowSubBanner</c>): выбор плейсмента, спавн префаба
    /// под ориентацию экрана, покупка и закрытие.
    ///
    ///  * Можно ли показывать, баннер решает сам по IsSubscribed — тому же методу модуля, в
    ///    который делегирует AmznGoDSDKCore.IsSubscribed (фасад модулю не виден, ответ один):
    ///    подписка активна — баннер не показывается, а открытый закрывается сам, каким бы
    ///    путём подписка ни появилась (покупка из баннера, restore, сверка).
    ///  * Пока неизвестно, есть ли подписка, запрос ждёт (до <see cref="StateWaitTimeoutSeconds"/>):
    ///    SDK читает сохранённые права только после инициализации модуля, а на устройстве честный
    ///    ответ даёт лишь сверка с Amazon. Без ожидания баннер мелькал бы у подписчика.
    ///  * Какую подписку показать: SKU указан — её; не указан — включённые подписки из SDK
    ///    Settings по кругу; передан набор пар (SKU, плейсмент) — эти пары по кругу. Уже
    ///    оформленные подписки в круге пропускаются.
    ///  * Плейсмент не указан — плейсменты подписки идут по кругу (у каждой подписки свой круг);
    ///    если он один, показывается он. Плейсменты без картинок в круге пропускаются.
    ///  * Круги сохраняются между запусками (<see cref="SubscriptionBannerRotation"/>).
    ///  * Подписки выключены параметром Remote Config (<see cref="SdkMonetization"/>) — баннер не
    ///    показывается, открытый и ожидающий закрываются с onClosed(false).
    ///  * Ориентация — по экрану устройства (ширина ≥ высоты — горизонтальный префаб). Повернули
    ///    экран при открытом баннере — баннер пересобирается под новую ориентацию.
    ///  * «Купить» покупает SKU этого баннера. Отказ и отмена покупки баннер не закрывают —
    ///    остаётся крестик.
    ///  * onClosed вызывается ровно один раз на принятый запрос; аргумент — активна ли подписка
    ///    по итогу (куплена или уже была), false — закрыли крестиком или показ не состоялся.
    /// </summary>
    internal sealed class SubscriptionBannerPresenter : MonoBehaviour
    {
        private const string Tag = "[SubscriptionBanner]";

        // Префабы копирует в generated Resources ModuleResourceSynchronizer, пока модуль IAP включён.
        private const string HorizontalPrefabPath = "AMZNGoDSDK/SubscriptionBannerHorizontal";
        private const string VerticalPrefabPath = "AMZNGoDSDK/SubscriptionBannerVertical";

        // Поверх игрового UI, но ниже баннера «нет сети» (InternetConnection, по умолчанию 10000):
        // без сети покупка всё равно не пройдёт, и игрок должен видеть именно это.
        private const int SortingOrder = 9000;

        // Под эти разрешения свёрстаны префабы.
        private static readonly Vector2 HorizontalReferenceResolution = new(1920f, 1080f);
        private static readonly Vector2 VerticalReferenceResolution = new(1080f, 1920f);

        private const float StateWaitTimeoutSeconds = 10f;

        private const string RotationPrefsKey = "AMZN_SubBannerRotation";

        /// <summary>
        /// Тестовая среда (Testing/IAPTestPanel) подставляет сюда симуляцию покупки там, где нет
        /// настоящего Appstore: в редакторе BuyProduct уходит в заглушку плагина и не отвечает.
        /// В релизном пакете Testing вырезан — поле всегда null, «купить» зовёт BuyProduct.
        /// </summary>
        internal static Action<string> PurchaseOverride;

        // Ключ круга «все включённые подписки» (к нему добавляется запрошенный плейсмент).
        private const string AllSubscriptionsKey = "*";

        private sealed class Request
        {
            // Кандидаты в порядке круга: SKU и плейсмент (null — плейсменты подписки по кругу).
            public List<(string Sku, string Placement)> Candidates;

            // Ключ круга между кандидатами; null — кандидат один, крутить нечего.
            public string RotationKey;

            public Action<bool> OnClosed;

            // Выбрано при показе.
            public string Sku;
            public SubscriptionBannerPlacement Placement;

            // Когда появляется крестик, Time.realtimeSinceStartup: пересборка под новую ориентацию
            // не должна начинать отсчёт заново.
            public float CloseButtonTime;
        }

        private struct Selection
        {
            public SubscriptionBannerProduct Config;
            public string Sku;
            public SubscriptionBannerPlacement Placement;
            public int CandidateIndex;

            // Позиция в круге плейсментов; -1 — плейсмент запрошен явно, круг не двигаем.
            public int PlacementIndex;
        }

        private InAppPurchaseModule _module;

        private SubscriptionBannerSettings _settings;
        private bool _settingsLoaded;

        // Круги сдвигаются только при состоявшемся показе: следующий кандидат по ключу набора и
        // следующий плейсмент каждой подписки.
        private SubscriptionBannerRotation _rotation;

        private SubscriptionBannerRotation Rotation =>
            _rotation ??= SubscriptionBannerRotation.FromJson(PlayerPrefs.GetString(RotationPrefsKey, string.Empty));

        private Request _pending;
        private float _pendingDeadline;

        private Request _current;
        private GameObject _root;
        private bool _shownHorizontal;

        public bool IsVisible => _root != null;

        internal void Bind(InAppPurchaseModule module) => _module = module;

        // Не только Cleanup модуля: хост могут уничтожить и без него — onClosed принятого
        // запроса всё равно должен прийти.
        private void OnDestroy() => Hide();

        /// <summary>
        /// Запрос показа. SKU не указан — включённые подписки из SDK Settings по кругу; плейсмент
        /// не указан — плейсменты подписки по кругу.
        ///
        /// true — баннер показан или будет показан, как только станет известно состояние подписки;
        /// тогда onClosed обязательно придёт. false — показа не будет и onClosed не вызывается
        /// (подписки уже активны, не настроены, уже открыт баннер).
        /// </summary>
        public bool Show(string sku, string placement, Action<bool> onClosed)
        {
            placement = Normalize(placement);

            if (string.IsNullOrWhiteSpace(sku))
            {
                var all = new List<(string Sku, string Placement)>();
                foreach (string id in _module.GetSubscriptionProductIds())
                    all.Add((id, placement));

                return TryShow(all, AllSubscriptionsKey + "|" + placement, explicitCandidates: false, onClosed);
            }

            var single = new List<(string Sku, string Placement)> { (sku.Trim(), placement) };
            return TryShow(single, null, explicitCandidates: true, onClosed);
        }

        /// <summary>
        /// Запрос показа одной из пар (SKU, плейсмент) — по кругу между вызовами с тем же набором.
        /// Пустой набор — все включённые подписки, как <see cref="Show(string, string, Action{bool})"/>
        /// без SKU.
        /// </summary>
        public bool Show(IReadOnlyList<(string sku, string placement)> banners, Action<bool> onClosed)
        {
            if (banners == null || banners.Count == 0)
                return Show(null, null, onClosed);

            var candidates = new List<(string Sku, string Placement)>(banners.Count);
            var key = new StringBuilder();
            foreach (var (sku, placement) in banners)
            {
                var candidate = (Sku: sku?.Trim(), Placement: Normalize(placement));
                candidates.Add(candidate);

                // Ключ круга — сам набор пар: повторные вызовы с тем же набором идут по одному кругу.
                key.Append(candidate.Sku).Append('|').Append(candidate.Placement).Append(';');
            }

            return TryShow(candidates, key.ToString(), explicitCandidates: true, onClosed);
        }

        private bool TryShow(List<(string Sku, string Placement)> candidates, string rotationKey,
                             bool explicitCandidates, Action<bool> onClosed)
        {
            if (SdkMonetization.IsDisabled)
            {
                Debug.Log($"{Tag} Подписки выключены через Remote Config — баннер не показан.");
                return false;
            }

            // Отсеиваем то, что показать нельзя в принципе. Явно запрошенное — с предупреждением;
            // в круге по всем подпискам подписка без картинок просто не участвует.
            var usable = new List<(string Sku, string Placement)>(candidates.Count);
            foreach (var candidate in candidates)
            {
                string problem = DescribeUnusable(candidate.Sku);
                if (problem == null)
                    usable.Add(candidate);
                else if (explicitCandidates)
                    Debug.LogWarning($"{Tag} {problem}");
            }

            if (usable.Count == 0)
            {
                if (!explicitCandidates)
                    Debug.LogWarning($"{Tag} Нет ни одной включённой подписки с картинками баннера " +
                                     "(SDK Settings → In-App Purchase → Subscription Banner).");
                return false;
            }

            // Все подписки уже активны — баннер не нужен. Тот же ответ, что AmznGoDSDKCore.IsSubscribed.
            if (AllSubscribed(usable))
                return false;

            if (IsVisible)
            {
                Debug.LogWarning($"{Tag} Уже открыт баннер '{_current.Sku}' — новый запрос пропущен.");
                return false;
            }

            var request = new Request
            {
                Candidates = usable,
                RotationKey = rotationKey,
                OnClosed = onClosed,
            };

            if (!IsSubscriptionStateKnown())
            {
                // Ждёт один запрос — последний: показывать подряд баннеры, накопленные за
                // время ожидания, игроку незачем.
                Request replaced = _pending;
                _pending = request;
                _pendingDeadline = Time.unscaledTime + StateWaitTimeoutSeconds;
                Debug.Log($"{Tag} {Describe(request)}: ждём, пока станет известно состояние подписки.");

                // Вытесненному — onClosed(false) уже после замены: его обработчик может снова
                // позвать ShowSubBanner, и тот должен увидеть новый запрос, а не этот же.
                if (replaced != null)
                    Finish(replaced, false);

                return true;
            }

            return Present(request);
        }

        /// <summary>Почему для SKU баннер не показать вовсе; null — показать можно.</summary>
        private string DescribeUnusable(string sku)
        {
            if (string.IsNullOrEmpty(sku))
                return "SKU не задан.";

            if (!_module.IsSubscriptionProduct(sku))
                return $"'{sku}' не настроен как включённая подписка (SDK Settings → In-App Purchase).";

            if (LoadSettings()?.Find(sku)?.FindFirstWithImage() == null)
                return $"Для '{sku}' не настроены картинки баннера (SDK Settings → In-App Purchase → Subscription Banner).";

            return null;
        }

        private bool AllSubscribed(List<(string Sku, string Placement)> candidates)
        {
            foreach (var candidate in candidates)
            {
                if (!_module.IsSubscribed(candidate.Sku))
                    return false;
            }

            return true;
        }

        private static string Normalize(string placement) =>
            string.IsNullOrWhiteSpace(placement) ? null : placement.Trim();

        private static string Describe(Request request) =>
            request.Candidates.Count == 1
                ? $"'{request.Candidates[0].Sku}'"
                : $"Подписки ({request.Candidates.Count})";

        /// <summary>Закрывает открытый баннер и отменяет ожидающий показа запрос.</summary>
        public void Hide()
        {
            if (_pending != null)
            {
                Request pending = _pending;
                _pending = null;
                Finish(pending, false);
            }

            Close(false);
        }

        private void Update()
        {
            if (SdkMonetization.IsDisabled && (_pending != null || IsVisible))
            {
                Hide();
                return;
            }

            if (_pending != null)
                TickPending();

            if (!IsVisible)
                return;

            // Баннер сам следит, что его можно держать на экране: подписка стала активной —
            // закрываемся. Дёшево (словарь прав) и не зависит от того, каким путём пришло право.
            if (_module.IsSubscribed(_current.Sku))
            {
                Close(true);
                return;
            }

            if (IsHorizontalScreen() != _shownHorizontal)
                Rebuild();
        }

        private void TickPending()
        {
            Request request = _pending;

            if (AllSubscribed(request.Candidates))
            {
                _pending = null;
                Finish(request, true);
                return;
            }

            if (IsSubscriptionStateKnown())
            {
                _pending = null;
                if (IsVisible || !Present(request))
                    Finish(request, false);
                return;
            }

            if (Time.unscaledTime >= _pendingDeadline)
            {
                _pending = null;
                Debug.LogWarning($"{Tag} {Describe(request)}: состояние подписки так и не стало известно " +
                                 $"за {StateWaitTimeoutSeconds:0} с (нет сети или стор не ответил) — баннер не показан.");
                Finish(request, false);
            }
        }

        /// <summary>
        /// Можно ли верить ответу «подписки нет». С настоящим Appstore — только после сверки с
        /// Amazon в этой сессии. Без него (редактор, десктоп) сверки не будет никогда: там
        /// достаточно загруженных сохранённых прав. На первом запуске ждём и ответа Remote Config:
        /// подписки могут быть выключены.
        /// </summary>
        private bool IsSubscriptionStateKnown()
        {
            if (!_module.IsInitialized || SdkMonetization.IsPending)
                return false;

#if UNITY_ANDROID && !UNITY_EDITOR
            return _module.IsRestored;
#else
            return true;
#endif
        }

        private bool Present(Request request)
        {
            if (!PickCandidate(request, out Selection selection))
                return false;

            request.Sku = selection.Sku;
            request.Placement = selection.Placement;
            request.CloseButtonTime = Time.realtimeSinceStartup + _module.SubscriptionBannerCloseButtonDelay;

            if (!Spawn(request, selection.Config))
                return false;

            _current = request;
            AdvanceRotation(request, selection);
            _module.NotifySubscriptionBannerVisibility(true);
            Debug.Log($"{Tag} Показан баннер '{request.Sku}', плейсмент '{request.Placement.Name}'.");
            return true;
        }

        private void AdvanceRotation(Request request, Selection selection)
        {
            if (request.RotationKey != null)
                Rotation.MarkShown(CandidateKey(request.RotationKey), selection.CandidateIndex);

            if (selection.PlacementIndex >= 0)
                Rotation.MarkShown(PlacementKey(selection.Sku), selection.PlacementIndex);

            PlayerPrefs.SetString(RotationPrefsKey, Rotation.ToJson());
            PlayerPrefs.Save();
        }

        // Префиксы разводят два вида кругов в одном хранилище.
        private static string CandidateKey(string rotationKey) => "set:" + rotationKey;
        private static string PlacementKey(string sku) => "sku:" + sku;

        /// <summary>
        /// Следующий по кругу кандидат с неоформленной подпиской; плейсмент у него — запрошенный
        /// или следующий по кругу этой подписки. false — показывать некого.
        /// </summary>
        private bool PickCandidate(Request request, out Selection selection)
        {
            int count = request.Candidates.Count;
            int start = request.RotationKey != null ? Rotation.GetNext(CandidateKey(request.RotationKey), count) : 0;

            for (int i = 0; i < count; i++)
            {
                int index = (start + i) % count;
                var (sku, placement) = request.Candidates[index];

                if (_module.IsSubscribed(sku))
                    continue;

                SubscriptionBannerProduct config = LoadSettings()?.Find(sku);
                if (config?.FindFirstWithImage() == null)
                    continue;

                selection = new Selection
                {
                    Config = config,
                    Sku = sku,
                    CandidateIndex = index,
                    Placement = ResolvePlacement(config, sku, placement, out int placementIndex),
                    PlacementIndex = placementIndex,
                };
                return true;
            }

            selection = default;
            return false;
        }

        private SubscriptionBannerPlacement ResolvePlacement(SubscriptionBannerProduct config, string sku,
                                                             string requested, out int circleIndex)
        {
            circleIndex = -1;

            if (requested != null)
            {
                SubscriptionBannerPlacement named = config.FindPlacement(requested);
                if (named != null)
                    return named;

                Debug.LogWarning($"{Tag} У '{config.ProductId}' нет плейсмента '{requested}' — показан плейсмент по умолчанию.");
                return config.Placements[0];
            }

            // По кругу, пропуская плейсменты без картинок: вместо них показался бы дубль чужой.
            int count = config.Placements.Count;
            int start = Rotation.GetNext(PlacementKey(sku), count);
            for (int i = 0; i < count; i++)
            {
                int index = (start + i) % count;
                SubscriptionBannerPlacement placement = config.Placements[index];
                if (placement != null && placement.HasImage)
                {
                    circleIndex = index;
                    return placement;
                }
            }

            // Недостижимо: PickCandidate берёт только подписки, у которых есть картинка.
            return config.Placements[0];
        }

        private bool Spawn(Request request, SubscriptionBannerProduct config)
        {
            bool horizontal = IsHorizontalScreen();

            // Нет картинки у запрошенного плейсмента — берём первую заданную, начиная с «default».
            Sprite background = request.Placement.GetBackground(horizontal);
            if (background == null)
            {
                SubscriptionBannerPlacement fallback = config?.FindFirstWithImage();
                if (fallback != null)
                    background = fallback.GetBackground(horizontal);
            }

            if (background == null)
            {
                Debug.LogError($"{Tag} У '{request.Sku}' не задано ни одной картинки баннера — показ отменён.");
                return false;
            }

            string prefabPath = horizontal ? HorizontalPrefabPath : VerticalPrefabPath;
            GameObject prefab = Resources.Load<GameObject>(prefabPath);
            if (prefab == null)
            {
                Debug.LogError($"{Tag} Префаб не найден в Resources/{prefabPath}. Он создаётся автоматически, " +
                               "пока модуль In-App Purchase включён в SDK Settings, — дождись окончания компиляции.");
                return false;
            }

            // Свой Canvas: префаб рассчитан на родительский Canvas, а баннер должен быть поверх
            // любого игрового UI и переживать смену сцен.
            var root = new GameObject("AMZNGoDSDK_SubscriptionBanner");
            DontDestroyOnLoad(root);

            var canvas = root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = SortingOrder;

            var scaler = root.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = horizontal ? HorizontalReferenceResolution : VerticalReferenceResolution;
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 0.5f;

            root.AddComponent<GraphicRaycaster>();

            GameObject instance = Instantiate(prefab, root.transform, false);
            var view = instance.GetComponent<SubscriptionBanner>();
            if (view == null)
            {
                Debug.LogError($"{Tag} На префабе {prefabPath} нет компонента {nameof(SubscriptionBanner)}.");
                Destroy(root);
                return false;
            }

            EnsureEventSystem();

            view.ContinueClicked += HandleContinue;
            view.CloseClicked += HandleClose;
            // The delay comes from SDK Settings, not from the prefab: games do not edit SDK prefabs.
            view.Show(background, request.CloseButtonTime - Time.realtimeSinceStartup);

            _root = root;
            _shownHorizontal = horizontal;
            return true;
        }

        private void Rebuild()
        {
            Request request = _current;
            DestroyView();

            SubscriptionBannerProduct config = LoadSettings()?.Find(request.Sku);
            if (!Spawn(request, config))
            {
                _current = null;
                _module.NotifySubscriptionBannerVisibility(false);
                Finish(request, false);
            }
        }

        private void HandleContinue()
        {
            if (_current == null)
                return;

            string sku = _current.Sku;
            Debug.Log($"{Tag} «Купить»: {sku}");

            // Баннер остаётся открытым, пока IsSubscribed не станет true (см. Update): окно
            // Amazon рисуется поверх, а при отказе игрок вернётся к тому же предложению.
            if (PurchaseOverride != null)
                PurchaseOverride(sku);
            else
                _module.BuyProduct(sku);
        }

        private void HandleClose() => Close(false);

        private void Close(bool subscribed)
        {
            Request request = _current;
            _current = null;
            DestroyView();

            if (request == null)
                return;

            _module.NotifySubscriptionBannerVisibility(false);
            Debug.Log($"{Tag} Баннер '{request.Sku}' закрыт ({(subscribed ? "подписка оформлена" : "без покупки")}).");
            Finish(request, subscribed);
        }

        private void DestroyView()
        {
            if (_root == null)
                return;

            Destroy(_root);
            _root = null;
        }

        // onClosed — игровой код: его исключение не должно ломать состояние баннера.
        private static void Finish(Request request, bool subscribed)
        {
            try { request.OnClosed?.Invoke(subscribed); }
            catch (Exception e) { Debug.LogError($"{Tag} onClosed handler threw: {e}"); }
        }

        private SubscriptionBannerSettings LoadSettings()
        {
            if (!_settingsLoaded)
            {
                _settingsLoaded = true;
                _settings = Resources.Load<SubscriptionBannerSettings>(SubscriptionBannerSettings.ResourcesPath);
            }

            return _settings;
        }

        private static bool IsHorizontalScreen() => Screen.width >= Screen.height;

        // В сцене может не быть EventSystem, а без него uGUI не доставляет клики.
        private static void EnsureEventSystem()
        {
            if (EventSystem.current != null)
                return;

#if UNITY_2023_1_OR_NEWER
            if (FindFirstObjectByType<EventSystem>() != null)
                return;
#else
            if (FindObjectOfType<EventSystem>() != null)
                return;
#endif

            new GameObject("EventSystem", typeof(EventSystem), typeof(StandaloneInputModule));
        }
    }
}
#endif
