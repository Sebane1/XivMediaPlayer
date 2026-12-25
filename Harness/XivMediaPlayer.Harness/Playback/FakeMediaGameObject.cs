namespace XivMediaPlayer.Harness.Playback;

/// <summary>
/// Minimal IMediaGameObject stand-ins so MediaManager can run without FFXIV/Dalamud.
/// </summary>
public sealed class FakeMediaGameObject : MediaPlayerCore.IMediaGameObject
{
    private readonly System.Numerics.Vector3 _position;

    public FakeMediaGameObject(string name, System.Numerics.Vector3? position = null)
    {
        Name = name;
        _position = position ?? System.Numerics.Vector3.Zero;
    }

    public string Name { get; }
    public System.Numerics.Vector3 Position => _position;
    public System.Numerics.Vector3 Rotation => System.Numerics.Vector3.Zero;
    public System.Numerics.Vector3 Forward => new(0, 0, 1);
    public System.Numerics.Vector3 Top => new(0, 1, 0);
    public string FocusedPlayerObject => string.Empty;
    public bool Invalid => false;
    public void Update() { }
}
