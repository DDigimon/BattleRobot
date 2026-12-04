using System;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;

namespace DGRobotWar.Chaos2
{
    /// <summary>
    /// Plays the complete imported flip clip once, including all four baked
    /// flipper/actuator nodes. This component does not read keyboard input.
    /// </summary>
    /// <remarks>
    /// TargetAnimator must be dedicated to this model: leave its Controller
    /// empty and do not drive it with Timeline, Animation or another playable
    /// graph. Assign the full, non-legacy Flipper_Demo import and disable Loop
    /// Time in its import settings. The supplied Chaos 2 clip ends closed.
    /// The component never changes the AnimationClip asset or its wrap mode.
    /// </remarks>
    [DisallowMultipleComponent]
    [AddComponentMenu("DG Robot War/Chaos 2 Flipper Player")]
    public sealed class Chaos2FlipperPlayer : RobotWeaponAction
    {
        [Tooltip("Dedicated Animator on the imported model. Controller must be empty; no other graph may drive it.")]
        public Animator TargetAnimator;

        [Tooltip("Complete non-legacy, non-looping imported flip clip, including the flipper and all actuator tracks.")]
        public AnimationClip Clip;
        public float PlaybackSpeed = 1f;

        public float NormalizedProgress => IsBusy && _duration > 0d
            ? Mathf.Clamp01((float)(_elapsed / _duration)) : 0f;

        private PlayableGraph _graph;
        private AnimationClipPlayable _clipPlayable;
        private Animator _playingAnimator;
        private AnimationClip _playingClip;
        private AnimatorCullingMode _previousCullingMode;
        private bool _hasSavedCullingMode;
        private bool _busy;
        private bool _reportedPlaybackFailure;
        private double _elapsed;
        private double _duration;

        public override bool IsBusy
        {
            get { return _busy && _graph.IsValid(); }
        }

        /// <summary>
        /// Starts one complete action. Returns false when busy, disabled or
        /// incorrectly configured. Rejected requests are never queued.
        /// </summary>
        public override bool TryActivate()
        {
            if (!isActiveAndEnabled || IsBusy)
                return false;

            // A graph can be invalidated externally. Clear its cached state
            // before accepting another request or evaluating a stale handle.
            if (_busy || _graph.IsValid())
                StopPlayback(true);

            Animator animator = TargetAnimator;
            AnimationClip clip = Clip;
            if (animator == null || clip == null || !animator.isActiveAndEnabled)
                return false;

            if (animator.runtimeAnimatorController != null || animator.hasBoundPlayables)
                return false;

            float length = clip.length;
            if (clip.legacy || clip.isLooping || !(length > 0f)
                || float.IsNaN(length) || float.IsInfinity(length))
                return false;

            // Cache the actual objects used by this playback. Inspector/code
            // reassignment of public fields must not redirect an existing graph.
            _playingAnimator = animator;
            _playingClip = clip;
            _duration = length;
            _elapsed = 0d;

            try
            {
                _previousCullingMode = animator.cullingMode;
                _hasSavedCullingMode = true;
                animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;

                _graph = PlayableGraph.Create("Chaos2 Flip");
                if (!_graph.IsValid())
                {
                    StopPlayback(false);
                    return false;
                }

                _graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
                _clipPlayable = AnimationClipPlayable.Create(_graph, clip);
                if (!_clipPlayable.IsValid())
                {
                    StopPlayback(false);
                    return false;
                }

                _clipPlayable.SetApplyFootIK(false);
                _clipPlayable.SetApplyPlayableIK(false);
                _clipPlayable.SetDuration(_duration);
                _clipPlayable.SetTime(0d);
                _clipPlayable.SetSpeed(1d);

                AnimationPlayableOutput output = AnimationPlayableOutput.Create(
                    _graph, "Chaos2 Flip Output", animator);
                if (!output.IsOutputValid())
                {
                    StopPlayback(false);
                    return false;
                }

                output.SetSourcePlayable(_clipPlayable);
                output.SetWeight(1f);
                _busy = true;
                _graph.Play();
                _graph.Evaluate(0f);
                return true;
            }
            catch (Exception exception)
            {
                ReportFailureOnce(exception);
                StopPlayback(true);
                return false;
            }
        }

        private void Update()
        {
            if (!_busy)
                return;

            if (!_graph.IsValid() || !_clipPlayable.IsValid()
                || _playingAnimator == null || _playingClip == null
                || !_playingAnimator.isActiveAndEnabled
                || _playingAnimator.runtimeAnimatorController != null)
            {
                StopPlayback(true);
                return;
            }

            // Use game time: a paused game also pauses the current action.
            float deltaTime = Time.deltaTime;
            if (!(deltaTime > 0f) || float.IsNaN(deltaTime) || float.IsInfinity(deltaTime))
                return;

            try
            {
                double remaining = _duration - _elapsed;
                if (remaining <= 0d)
                {
                    StopPlayback(true);
                    return;
                }

                float speed = float.IsFinite(PlaybackSpeed) ? Mathf.Clamp(PlaybackSpeed, 0.25f, 4f) : 1f;
                double step = Math.Min((double)deltaTime * speed, remaining);
                _graph.Evaluate((float)step);
                _elapsed += step;

                if (_elapsed >= _duration)
                    StopPlayback(true);
            }
            catch (Exception exception)
            {
                // Cleanup clears _busy, so a broken graph cannot throw again
                // on every Update while leaving the weapon permanently busy.
                ReportFailureOnce(exception);
                StopPlayback(true);
            }
        }

        private void OnDisable()
        {
            StopPlayback(true);
        }

        /// <summary>Cancel the old owner's animation target without queuing a new action.</summary>
        public void CancelForExternalSession()
        {
            StopPlayback(true);
        }

        private void OnDestroy()
        {
            StopPlayback(false);
        }

        private void StopPlayback(bool restoreClosed)
        {
            _busy = false;
            try
            {
                if (restoreClosed)
                    TrySampleClosedPose();
            }
            finally
            {
                try
                {
                    if (_graph.IsValid())
                        _graph.Destroy();
                }
                catch (Exception exception)
                {
                    ReportFailureOnce(exception);
                }
                finally
                {
                    _graph = default(PlayableGraph);
                    _clipPlayable = default(AnimationClipPlayable);
                    if (_hasSavedCullingMode && _playingAnimator != null)
                        _playingAnimator.cullingMode = _previousCullingMode;
                    _hasSavedCullingMode = false;
                    _playingAnimator = null;
                    _playingClip = null;
                    _elapsed = 0d;
                    _duration = 0d;
                }
            }
        }

        private void TrySampleClosedPose()
        {
            if (_playingAnimator == null || _playingClip == null)
                return;

            if (_graph.IsValid() && _clipPlayable.IsValid()
                && _playingAnimator.isActiveAndEnabled)
            {
                try
                {
                    // Sampling the exact final time avoids a one-frame-short
                    // stop after float deltaTime accumulation or a long frame.
                    _clipPlayable.SetSpeed(0d);
                    _clipPlayable.SetTime(_duration);
                    _clipPlayable.SetDone(false);
                    _graph.Evaluate(0f);
                    return;
                }
                catch (Exception exception)
                {
                    ReportFailureOnce(exception);
                }
            }

            // When the GameObject/Animator is being disabled, its graph may no
            // longer evaluate. This transform-clip fallback is best-effort and
            // does not mutate the clip asset or require an AnimatorController.
            try
            {
                _playingClip.SampleAnimation(_playingAnimator.gameObject, (float)_duration);
            }
            catch (Exception exception)
            {
                ReportFailureOnce(exception);
            }
        }

        private void ReportFailureOnce(Exception exception)
        {
            if (_reportedPlaybackFailure)
                return;

            _reportedPlaybackFailure = true;
            Debug.LogWarning("Chaos 2 flip playback stopped: " + exception.Message, this);
        }
    }
}
