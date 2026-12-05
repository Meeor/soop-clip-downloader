namespace Soop;

public sealed class ClipConcurrency
{
    public const int Maximum = 6;
    public int Active { get; private set; }
    private bool singleActive;

    public bool CanStart(bool parallel, int limit) =>
        Active < Math.Clamp(limit, 1, Maximum) && (parallel || !singleActive);

    public void Start(bool parallel)
    {
        Active++;
        if (!parallel) singleActive = true;
    }

    public void Finish(bool parallel)
    {
        Active--;
        if (!parallel) singleActive = false;
    }
}
