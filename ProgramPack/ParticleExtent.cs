// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;

namespace MCDesktop
{
    /// <summary>
    /// 粒子相对发射点的最大活动范围（**格单位**，不含 tile 换算）。
    /// 只描述"往外能跑多远"，四个方向都是 ≥0 的值。
    /// </summary>
    public struct ParticleExtent
    {
        public float Left;
        public float Right;
        public float Up;
        public float Down;

        public static readonly ParticleExtent Zero = new ParticleExtent();

        public bool IsEmpty => Left <= 0f && Right <= 0f && Up <= 0f && Down <= 0f;

        public void Union(in ParticleExtent other)
        {
            if (other.Left > Left) Left = other.Left;
            if (other.Right > Right) Right = other.Right;
            if (other.Up > Up) Up = other.Up;
            if (other.Down > Down) Down = other.Down;
        }

        public override string ToString()
            => $"L{Left:0.###} R{Right:0.###} U{Up:0.###} D{Down:0.###}";
    }

    /// <summary>
    /// 预测某种粒子的最坏活动范围。纯逻辑，不碰渲染、不读世界：只按 <see cref="ParticleInfo"/>
    /// 的参数和 <c>SpawnParticle</c> 里的生成规则模拟一遍"无墙"轨迹。
    ///
    /// 为什么按无墙算：撞墙只会让粒子提前停下，范围变**小**，所以无墙就是最坏情况。
    /// 结果只依赖格单位的参数，因此缩放（tile）变化时不需要重算，直接乘 tile 即可。
    /// </summary>
    public static class ParticleExtentPredictor
    {
        /// <summary>固定模拟步长，与渲染帧率无关。</summary>
        public const float StepSeconds = 1f / 60f;

        /// <summary>生命周期随机倍率的上界（<c>SpawnParticle</c> 用 0.85~1.15）。</summary>
        private const float LifetimeMaxScale = 1.15f;

        /// <summary>篝火烟雾的初始上升速度区间（<c>SpawnParticle</c> 写死 0.8~1.2）。</summary>
        private const float CampfireSmokeRiseMin = 0.8f;
        private const float CampfireSmokeRiseMax = 1.2f;

        private static readonly Dictionary<string, Entry> Cache = new Dictionary<string, Entry>(StringComparer.Ordinal);

        private struct Entry
        {
            public int Signature;
            public ParticleExtent Extent;
        }

        /// <summary>
        /// 预测该粒子类型的范围。<paramref name="particleId"/> 用于识别写死在类型名上的行为
        /// （CampfireSmoke 的速度、Firefly 的漂移），传 null 时按 <see cref="ParticleInfo"/> 推断。
        /// <paramref name="fallCells"/> 是"落叶从生成点掉到地面要走多少格"：
        /// 落叶的寿命由 <c>SpawnParticle</c> 按落地高度重新算过（远大于 <see cref="ParticleInfo.Lifetime"/>），
        /// 水平漂移发生在整个下落过程里，不传这个值就会把边界算短、叶子飘到一半被窗口切断。
        /// </summary>
        public static ParticleExtent Predict(ParticleInfo info, string particleId, float fallCells = 0f)
        {
            if (info == null)
                return ParticleExtent.Zero;

            float fall = Math.Max(0f, MathF.Round(fallCells * 2f) * 0.5f);   // 量化到 0.5 格，缓存能命中
            int signature = SignatureOf(info, particleId, fall);
            string key = particleId ?? string.Empty;
            if (Cache.TryGetValue(key, out Entry cached) && cached.Signature == signature)
                return cached.Extent;

            ParticleExtent extent = Simulate(info, particleId, fall);
            Cache[key] = new Entry { Signature = signature, Extent = extent };
            return extent;
        }

        private static ParticleExtent Simulate(ParticleInfo info, string particleId, float fallCells)
        {
            float spread = Math.Max(0f, info.Spread);
            float drift = Math.Abs(info.Drift);
            float lifetime = Math.Max(0.05f, info.Lifetime * LifetimeMaxScale);

            bool isCampfireSmoke = string.Equals(particleId, "CampfireSmoke", StringComparison.OrdinalIgnoreCase);
            bool isFirefly = string.Equals(particleId, "Firefly", StringComparison.OrdinalIgnoreCase);
            bool isFalling = string.Equals(info.Behavior, "Falling", StringComparison.OrdinalIgnoreCase);
            float travelSpeed = info.Travel / Math.Max(info.Lifetime, 0.1f);

            // 落叶：真正飞多久由"掉到地面要多少格"决定，而不是配置里的 Lifetime。
            // 下落距离本身留在世界内部（会撞到地面），所以只有水平方向要按这个时长放宽。
            float horizontalLifetime = lifetime;
            if (isFalling && fallCells > 0f && travelSpeed > 0f)
                horizontalLifetime = Math.Max(lifetime, fallCells / travelSpeed);

            float verticalSpeed;
            if (isCampfireSmoke)
                verticalSpeed = CampfireSmokeRiseMax;
            else if (string.Equals(info.Behavior, "Rising", StringComparison.OrdinalIgnoreCase))
                verticalSpeed = travelSpeed;
            else if (isFalling)
                verticalSpeed = -travelSpeed;
            else if (isFirefly)
                verticalSpeed = Math.Max(drift * 0.25f, 0.05f);
            else if (string.Equals(info.Behavior, "Orbit", StringComparison.OrdinalIgnoreCase))
                verticalSpeed = travelSpeed > 0f ? travelSpeed : 0.25f;
            else if (string.Equals(info.Behavior, "Drifting", StringComparison.OrdinalIgnoreCase))
                verticalSpeed = Math.Abs(travelSpeed * 0.2f);
            else
                verticalSpeed = 0f;

            // 水平方向：速度大小取上限、方向取最坏方向；Orbit 让速度方向旋转，
            // 位移上界仍是 |v| * t（不追求更紧的圆半径，安全优先）。
            float rise = verticalSpeed > 0f ? verticalSpeed * lifetime : 0f;
            float fall = verticalSpeed < 0f ? -verticalSpeed * lifetime : 0f;
            if (fallCells > 0f && isFalling)
                fall = fallCells;   // 落叶确实会落到地面：竖直方向按实际下落格数

            // 精灵尺寸也占地方：屏幕中心在 (X + OffsetX, SizeY - Y + OffsetY)，
            // 换成世界坐标就是"精灵中心在 (x + OffsetX, y - OffsetY)"。
            float halfWidth = Math.Max(0f, info.Width) * 0.5f;
            float halfHeight = Math.Max(0f, info.Height) * 0.5f;
            float anchorY = Math.Clamp(info.AnchorY, 0f, 1f);

            // 都相对"发射点所在格子的外边界"来算：格子在世界最外侧时，
            // 这些值就是窗口需要额外留出的 padding。
            var extent = new ParticleExtent
            {
                Left = Math.Max(0f, 0.5f + spread + drift * horizontalLifetime + halfWidth - info.OffsetX - 1f),
                Right = Math.Max(0f, 0.5f + spread + drift * horizontalLifetime + halfWidth + info.OffsetX - 1f),
                Up = Math.Max(0f, anchorY + rise - info.OffsetY + halfHeight - 1f),
                Down = Math.Max(0f, fall + info.OffsetY + halfHeight - anchorY),
            };
            return extent;
        }

        private static int SignatureOf(ParticleInfo info, string particleId, float fallCells)
        {
            var hash = new HashCode();
            hash.Add(particleId ?? string.Empty, StringComparer.Ordinal);
            hash.Add(info.Behavior ?? string.Empty, StringComparer.Ordinal);
            hash.Add(info.Width);
            hash.Add(info.Height);
            hash.Add(info.OffsetX);
            hash.Add(info.OffsetY);
            hash.Add(info.Lifetime);
            hash.Add(info.Travel);
            hash.Add(info.Drift);
            hash.Add(info.Spread);
            hash.Add(info.AnchorY);
            hash.Add(fallCells);
            return hash.ToHashCode();
        }
    }
}
