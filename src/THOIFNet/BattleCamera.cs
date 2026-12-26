using System;

namespace THOIFNet;

// World-space camera constraints from the active arena. The guest has no native
// boss and its disabled CameraFollow does not initialize the scene's ranges.
internal struct BattleFocus
{
    internal float BossX, BossY, MaxSize;
    internal float Left, Right, Bottom, Top;
    internal float MinX, MaxX, MinY, MaxY;
    internal bool Active => MaxSize > 0;
}

// Each screen follows its own player. Only the camera moves, never the actors.
internal struct BattleCamera
{
    internal float X, Y, Size;

    internal void Frame(in BattleFocus focus, float playerX, float playerY,
        float baseSize, float aspect, float deltaTime)
    {
        // Use the native zoom unless the two targets need more room. Widen
        // immediately for a leap, then ease back in without pumping the zoom.
        const float horizontal = .87f, vertical = .76f;
        float dx = focus.BossX - playerX, dy = focus.BossY - playerY;
        float needed = Math.Max(Math.Abs(dx) / (2 * aspect * horizontal), Math.Abs(dy) / (2 * vertical));
        float maxSize = Math.Max(baseSize, focus.MaxSize);
        float targetSize = Math.Max(baseSize, Math.Min(needed, maxSize));
        float dt = Math.Max(0, deltaTime);
        float blend = Size > 0 ? 1 - (float)Math.Exp(-dt * 9) : 1;
        Size = Size <= targetSize ? targetSize :
            Math.Min(maxSize, targetSize + (Size - targetSize) * (float)Math.Exp(-dt * 4));

        float halfWidth = Size * aspect;
        X = Axis(X, playerX, focus.BossX, playerX + dx * .4f, blend,
            halfWidth, horizontal, focus.Left, focus.Right, focus.MinX, focus.MaxX);
        Y = Axis(Y, playerY, focus.BossY, playerY + dy * .4f + Size * .22f, blend,
            Size, vertical, focus.Bottom, focus.Top, focus.MinY, focus.MaxY);
    }

    private static float Axis(float previous, float player, float boss, float target, float blend,
        float halfSpan, float margin, float lowWall, float highWall, float min, float max)
    {
        float safe = halfSpan * margin;
        // Intersect the two safe areas. If the arena is wider than the maximum
        // zoom, keep the player on screen and show as much of the attack as fits.
        float low = Math.Max(player, boss) - safe, high = Math.Min(player, boss) + safe;
        float center = low <= high ? Clamp(previous + (target - previous) * blend, low, high)
            : player + (boss > player ? safe : -safe);
        if (highWall > lowWall)
            center = highWall - lowWall <= halfSpan * 2
                ? (lowWall + highWall) * .5f : Clamp(center, lowWall + halfSpan, highWall - halfSpan);
        if (min != 0 || max != 0) center = Clamp(center, min, max);
        return center;
    }

    // Native BattlePanel has top, left and right indicators. Intersect the
    // ray from the viewport center with the edge of this particular screen.
    internal static (byte Direction, float X, float Y) Marker(float viewportX, float viewportY)
    {
        float x = viewportX - .5f, y = viewportY - .5f;
        float edge = Math.Max(Math.Abs(x), Math.Abs(y));
        if (edge <= .5f) return default;
        byte direction = Math.Abs(x) >= Math.Abs(y) ? (byte)(x < 0 ? 2 : 4) : (byte)(y > 0 ? 1 : 0);
        return (direction, .5f + .5f * x / edge, .5f + .5f * y / edge);
    }

    private static float Clamp(float value, float low, float high) => Math.Max(low, Math.Min(value, high));
}
