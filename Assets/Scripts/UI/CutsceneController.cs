using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.Playables;
using Zenject;
using static EnumData;

/// <summary>
/// Проигрывает заскриптованную катсцену (Timeline / PlayableDirector)
/// и гарантирует, что мир после неё выглядит ровно так же, как до начала.
///
/// Что делает:
///  1. Снимает снимок состояния каждого объекта из _restoreTargets
///     (активность, трансформ, состояние аниматора).
///  2. Переключает игру в GameMode.cutscene — игрок заблокирован
///     (не ходит / не вертит камерой), но время идёт, чтобы Timeline
///     и DOTween могли анимировать. Курсор на это время скрывается.
///  3. Проигрывает Timeline.
///  4. По окончании Timeline восстанавливает снимок, переключает режим
///     на заданный и вызывает _onFinished.
///
/// Зачем явный снимок: Timeline откатывает состояние свойств, которые
/// анимировал через Animation Tracks, но кастомные треки (всё, что
/// переключает GameObject или пишет поле из скрипта) автоматически
/// не откатываются. Снимок всех затронутых объектов заранее делает
/// «выход из катсцены» одной детерминированной операцией вместо
/// «надеемся, что каждый трек убрал за собой».
/// </summary>
public class CutsceneController : MonoBehaviour
{
    [Header("Timeline")]
    [Tooltip("PlayableDirector, содержащий ассет Timeline для катсцены.")]
    [SerializeField] private PlayableDirector _director;

    [Header("Восстановление состояния")]
    [Tooltip("Объекты, состояние которых снимается до катсцены и восстанавливается после. Добавь каждый GameObject, который Timeline двигает, показывает/прячет или переанимирует.")]
    [SerializeField] private GameObject[] _restoreTargets;

    [Header("Поток")]
    [Tooltip("Игровой режим, в который нужно вернуться по окончании катсцены.")]
    [SerializeField] private GameMode _modeOnFinish = GameMode.outdoors;
    [Tooltip("Вызывается после восстановления состояния и переключения режима обратно.")]
    [SerializeField] private UnityEvent _onFinished;

    [Inject] private GameModeManager _gameMode;

    // Снимок состояния одного объекта.
    private class Snapshot
    {
        public GameObject Go;
        public bool ActiveSelf;
        public Vector3 Position;
        public Quaternion Rotation;
        public Vector3 LocalScale;
        public bool AnimatorEnabled;
        public int AnimatorStateHash;
        public float AnimatorNormalizedTime;
    }

    private readonly List<Snapshot> _snapshots = new List<Snapshot>();
    private bool _playing;
    private bool _cursorWasVisible;
    private CursorLockMode _cursorLockState;

    /// <summary>True, пока катсцена проигрывается.</summary>
    public bool IsPlaying => _playing;

    private void Awake()
    {
        if (_director != null) _director.stopped += OnDirectorStopped;
    }

    private void Update()
    {
        if (!_playing) return;
        if (_director == null || !_director.playableGraph.IsValid() || !_director.playableGraph.IsPlaying())
        {
            Finish();
        }
    }

    private void OnDestroy()
    {
        if (_director != null) _director.stopped -= OnDirectorStopped;
        if (_playing) Finish();
    }

    /// <summary>
    /// Запустить катсцену. Безопасно вызывать дважды — второй вызов
    /// игнорируется, пока последовательность уже идёт.
    /// </summary>
    public void Play()
    {
        if (_playing) return;
        if (_director == null || _director.playableAsset == null)
        {
            Debug.LogWarning("CutsceneController: Timeline не назначен, нечего проигрывать.");
            return;
        }

        _playing = true;
        CaptureState();

        Debug.Log($"[Катсцена] проигрывается '{_director.playableAsset.name}' " +
                  $"({(_restoreTargets != null ? _restoreTargets.Length : 0)} целей восстановления, " +
                  $"режим по окончании: {_modeOnFinish})");

        // Запоминаем курсор, чтобы вернуть его точно как было.
        _cursorWasVisible = Cursor.visible;
        _cursorLockState = Cursor.lockState;
        Cursor.lockState = CursorLockMode.Locked;
        Cursor.visible = false;

        if (_gameMode != null) _gameMode.ChangeMode(GameMode.cutscene);

        _director.time = 0;
        _director.Play();
    }

    /// <summary>
    /// Досрочно остановить катсцену, восстановить мир и вызвать _onFinished.
    /// Используется кнопкой «пропустить», если она нужна.
    /// </summary>
    public void Stop()
    {
        if (!_playing) return;
        if (_director != null) _director.Stop();
        // OnDirectorStopped выполняет восстановление; но если директор
        // не проигрывал, stopped не выстрелит — завершаем вручную.
        if (_playing) Finish();
    }

    private void OnDirectorStopped(PlayableDirector director)
    {
        Finish();
    }

    private void Finish()
    {
        Debug.Log($"[Катсцена] Finish, _gameMode = {(_gameMode == null ? "NULL" : _gameMode.GetType().Name)}, modeOnFinish = {_modeOnFinish}");
        if (_gameMode != null) _gameMode.ChangeMode(_modeOnFinish);
        Debug.Log($"[Катсцена] ChangeMode вызван");

        if (!_playing) return;
        _playing = false;

        RestoreState();

        Cursor.visible = _cursorWasVisible;
        Cursor.lockState = _cursorLockState;

        if (_gameMode != null) _gameMode.ChangeMode(_modeOnFinish);

        _onFinished?.Invoke();
    }

    private void CaptureState()
    {
        _snapshots.Clear();
        if (_restoreTargets == null) return;

        for (int i = 0; i < _restoreTargets.Length; i++)
        {
            var go = _restoreTargets[i];
            if (go == null) continue;

            var snap = new Snapshot
            {
                Go = go,
                ActiveSelf = go.activeSelf,
                Position = go.transform.position,
                Rotation = go.transform.rotation,
                LocalScale = go.transform.localScale,
            };

            var animator = go.GetComponentInChildren<Animator>();
            if (animator != null)
            {
                snap.AnimatorEnabled = animator.enabled;
                if (animator.enabled && animator.runtimeAnimatorController != null)
                {
                    var info = animator.GetCurrentAnimatorStateInfo(0);
                    snap.AnimatorStateHash = info.fullPathHash;
                    snap.AnimatorNormalizedTime = info.normalizedTime;
                }
            }

            _snapshots.Add(snap);

            Debug.Log($"[Снимок] {go.name}: active={snap.ActiveSelf}, pos={snap.Position}, animator={(animator != null)}");

        }
    }

    private void RestoreState()
    {
        Debug.Log("RestoreState() called");
        for (int i = 0; i < _snapshots.Count; i++)
        {
            var s = _snapshots[i];
            if (s.Go == null) continue;

            // Сначала восстанавливаем активность: у деактивированного объекта
            // нельзя надёжно трогать трансформ или аниматор.
            if (s.Go.activeSelf != s.ActiveSelf) s.Go.SetActive(s.ActiveSelf);

            var t = s.Go.transform;
            t.position = s.Position;
            t.rotation = s.Rotation;
            t.localScale = s.LocalScale;

            var animator = s.Go.GetComponentInChildren<Animator>();
            if (animator != null)
            {
                if (!s.AnimatorEnabled)
                {
                    animator.enabled = false;
                }
                else
                {
                    animator.enabled = true;
                    if (s.AnimatorStateHash != 0 && animator.runtimeAnimatorController != null)
                        animator.Play(s.AnimatorStateHash, 0, s.AnimatorNormalizedTime);
                }
            }
        }
        _snapshots.Clear();
    }
}