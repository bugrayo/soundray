namespace SoundRay.Services;

public enum ToastKind
{
    Info,
    Success,
    Error,
    Warning
}

public sealed class ToastMessage
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string Title { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public ToastKind Kind { get; init; }
    public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;

    public bool IsSuccess => Kind == ToastKind.Success;
    public bool IsError => Kind == ToastKind.Error;
    public bool IsWarning => Kind == ToastKind.Warning;
    public bool IsInfo => Kind == ToastKind.Info;

    public string Glyph => Kind switch
    {
        ToastKind.Success => "\uE73E",
        ToastKind.Error => "\uE7BA",
        ToastKind.Warning => "\uE7BA",
        _ => "\uE946"
    };
}

/// <summary>Uygulama içi bildirim (toast) yayınlar. Her iş parçacığından çağrılabilir.</summary>
public class NotificationService
{
    public event Action<ToastMessage>? Raised;

    public void Show(string title, string message = "", ToastKind kind = ToastKind.Info)
        => Raised?.Invoke(new ToastMessage { Title = Loc.Tr(title), Message = Loc.Tr(message), Kind = kind });

    public void Info(string title, string message = "") => Show(title, message, ToastKind.Info);
    public void Success(string title, string message = "") => Show(title, message, ToastKind.Success);
    public void Error(string title, string message = "") => Show(title, message, ToastKind.Error);
    public void Warning(string title, string message = "") => Show(title, message, ToastKind.Warning);
}
