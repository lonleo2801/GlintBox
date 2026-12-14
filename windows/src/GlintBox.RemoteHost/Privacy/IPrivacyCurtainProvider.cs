namespace GlintBox.RemoteHost.Privacy;

public interface IPrivacyCurtainProvider : IDisposable
{
    bool IsActive { get; }
    event Action<bool>? StateChanged;
    void SetEnabled(bool enabled);
}
