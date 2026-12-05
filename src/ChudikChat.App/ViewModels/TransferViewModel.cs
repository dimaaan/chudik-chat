using ChudikChat.Core.Transfer;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ChudikChat.App.ViewModels;

public partial class TransferViewModel : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText))]
    [NotifyPropertyChangedFor(nameof(CanCancel))]
    [NotifyPropertyChangedFor(nameof(IsFinished))]
    [NotifyPropertyChangedFor(nameof(CanOpenFolder))]
    public partial TransferState State { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText))]
    public partial double Fraction { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText))]
    public partial string? Error { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOpenFolder))]
    public partial string? DestinationPath { get; set; }

    /// <summary>
    /// Скорость и остаток времени идущей передачи: «11,2 МБ/с · осталось 3 мин».
    /// null — судить пока не по чему, и в строке стоит один процент.
    /// </summary>
    /// <remarks>
    /// Свойство, а не часть <see cref="StateText"/>, вычисляемая на лету: процент
    /// обновляется с каждым отчётом, до десяти раз в секунду, а скорость — раз
    /// в секунду, из <see cref="RefreshRate"/>. С каждым отчётом число мелькало бы
    /// быстрее, чем его успевают прочесть.
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText))]
    public partial string? RateText { get; private set; }

    private readonly TransferRate _rate = new();

    public required Guid TransferId { get; init; }

    public required string RootName { get; init; }

    public required bool IsIncoming { get; init; }

    // Байты не наблюдаемые: на экране их нет. Из них строка собеседника в списке
    // складывает долю для заливки по всем его передачам — см. PeerViewModel.ApplyTransfer.
    public long TransferredBytes { get; private set; }

    public long TotalBytes { get; private set; }

    public string Title => IsIncoming ? $"⇩ {RootName}" : $"⇧ {RootName}";

    public bool CanCancel => State is TransferState.Offered or TransferState.Running;

    public bool IsFinished => !CanCancel;

    public bool CanOpenFolder => State == TransferState.Completed
        && IsIncoming
        && !string.IsNullOrEmpty(DestinationPath);

    public string StateText => State switch
    {
        TransferState.Offered => IsIncoming ? "ждём вашего решения" : "ждём ответа",
        TransferState.Running => RateText is null ? $"{Fraction:P0}" : $"{Fraction:P0}{Separator}{RateText}",
        TransferState.Completed => IsIncoming ? "принято" : "отправлено",
        TransferState.Declined => Error is null ? "отклонено" : $"отклонено: {Error}",
        TransferState.Cancelled => "отменено",
        _ => Error is null ? "не удалось" : $"не удалось: {Error}",
    };

    public void Apply(TransferProgress progress)
    {
        TransferredBytes = progress.TransferredBytes;
        TotalBytes = progress.TotalBytes;

        if (progress.State == TransferState.Running)
            _rate.Add(Now, progress.TransferredBytes);

        State = progress.State;
        Fraction = progress.Fraction;
        Error = progress.Error;

        if (!string.IsNullOrEmpty(progress.DestinationPath))
            DestinationPath = progress.DestinationPath;
    }

    /// <summary>
    /// Пересчитывает <see cref="RateText"/>. Зовётся раз в секунду, пока передача идёт.
    /// </summary>
    /// <remarks>
    /// По таймеру, а не по отчётам: вставшая передача отчётов не шлёт вовсе, и скорость
    /// застыла бы на последнем значении — с обещанием дойти за пару минут. По таймеру
    /// она спадает до нуля, а оценка времени пропадает.
    ///
    /// Когда пройдено всё, а передача ещё ждёт подтверждения, остаётся один процент:
    /// скорость, спадающая к нулю на «100 %», выглядела бы так, будто что-то встало.
    /// </remarks>
    public void RefreshRate()
    {
        var now = Now;

        if (_rate.BytesPerSecond(now) is not { } speed || TransferredBytes >= TotalBytes)
        {
            RateText = null;
            return;
        }

        // Неразрывный пробел, как и в остатке времени: «МБ/с» не отрывается от числа.
        var text = $"{MainViewModel.Size((long)speed).Replace(' ', '\u00A0')}/с";

        if (_rate.Remaining(now, TotalBytes) is { } remaining)
            text += Separator + TransferRate.RemainingText(remaining);

        RateText = text;
    }

    /// <summary>
    /// Между процентом, скоростью и остатком. Перед точкой пробел неразрывный, после — обычный:
    /// подпись под полоской узкая, на телефоне она переносится, и перенос встаёт только
    /// после точки — ни одна строка не начинается с неё.
    /// </summary>
    private const string Separator = "\u00A0· ";

    /// <summary>Монотонные часы для оценки скорости: перевод системного времени их не сдвигает.</summary>
    private static TimeSpan Now => TimeSpan.FromMilliseconds(Environment.TickCount64);

    public static TransferViewModel From(TransferProgress progress)
    {
        var model = new TransferViewModel
        {
            TransferId = progress.TransferId,
            RootName = progress.RootName,
            IsIncoming = progress.Direction == TransferDirection.Incoming,
        };

        model.Apply(progress);
        return model;
    }
}
