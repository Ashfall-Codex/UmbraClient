namespace UmbraSync.UI.Components;

public sealed class SlideMotion
{
    private const float SlideSeconds = 0.26f;
    private const float ResizeSpeed = 16f;

    private float _progress;
    private float _height;
    private float _elapsed;

    public float VisibleHeight => MathF.Round(_height * _progress * _progress * (3f - 2f * _progress));

    public float ContentOffset => _progress >= 1f ? 0f : VisibleHeight - MathF.Round(_height);

    public void Snap(bool open) => _progress = open ? 1f : 0f;

    public void Advance(bool open, float elapsed, float estimatedHeight)
    {
        if (_height <= 0f) _height = estimatedHeight;
        _elapsed = Math.Clamp(elapsed, 0f, 0.05f);
        float step = _elapsed / SlideSeconds;
        _progress = Math.Clamp(_progress + (open ? step : -step), 0f, 1f);
    }

    public void Measure(float height)
    {
        float gap = height - _height;
        if (_progress < 1f || MathF.Abs(gap) < 0.5f) _height = height;
        else _height += gap * (1f - MathF.Exp(-ResizeSpeed * _elapsed));
    }
}
