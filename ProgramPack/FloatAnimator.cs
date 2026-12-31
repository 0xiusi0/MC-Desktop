// Designed & Programmed By Theseus_Xiusi
using System;

namespace MCDesktop
{
    public class FloatAnimator
    {
        public float Current { get; private set; }
        public float StartValue { get; private set; }
        public float TargetValue { get; private set; }
        public float Duration { get; set; } = 0.2f;
        public float Elapsed { get; private set; }
        public bool IsAnimating { get; private set; }

        public void SetTarget(float target)
        {
            if (!float.IsFinite(target))
                return;

            if (IsAnimating && Math.Abs(TargetValue - target) < 0.0001f)
                return;

            if (Math.Abs(Current - target) < 0.0001f)
            {
                Current = target;
                StartValue = target;
                TargetValue = target;
                Elapsed = 0f;
                IsAnimating = false;
                return;
            }

            StartValue = Current;
            TargetValue = target;
            Elapsed = 0f;
            IsAnimating = true;
        }

        public void Update(float dt)
        {
            if (!IsAnimating)
                return;

            if (!float.IsFinite(dt) || dt <= 0f)
                return;

            if (!float.IsFinite(Duration) || Duration <= 0f)
            {
                Current = TargetValue;
                Elapsed = 0f;
                IsAnimating = false;
                return;
            }

            Elapsed += dt;
            if (Elapsed >= Duration)
            {
                Current = TargetValue;
                IsAnimating = false;
                return;
            }

            float t = Math.Clamp(Elapsed / Duration, 0f, 1f);
            Current = StartValue + (TargetValue - StartValue) * EaseInOutQuad(t);
        }

        private static float EaseInOutQuad(float t) =>
            t < 0.5f
                ? 2f * t * t
                : 1f - MathF.Pow(-2f * t + 2f, 2f) / 2f;
    }
}
