using ChudikChat.App.ViewModels;
#if IOS
using ChudikChat.Core.Transfer;
#endif

namespace ChudikChat.App.Services;

/// <summary>
/// Не даёт экрану iPhone погаснуть, пока идёт передача.
/// </summary>
/// <remarks>
/// Погасший экран для iPhone — то же сворачивание: Чудик уходит из сети, и передача
/// обрывается, — см. <c>OffScreen</c>. Телефон, оставленный докачивать видео, гас бы
/// через полминуты сам.
///
/// Своё предложение, на которое собеседник ещё не ответил, тоже считается: отвечать ему
/// дают пять минут. Чужое — нет: ответ на него за тем, кто и так держит телефон в руках.
///
/// На остальных платформах метод ничего не делает: погасший экран там передачу не обрывает.
/// </remarks>
public static class ScreenAwake
{
#if IOS
    private static readonly HashSet<Guid> Busy = [];
#endif

    /// <summary>Зовётся на каждое изменение передачи, из главного потока.</summary>
    public static void Follow(TransferViewModel transfer)
    {
#if IOS
        var busy = transfer.State == TransferState.Running
            || (transfer.State == TransferState.Offered && !transfer.IsIncoming);

        if (busy ? Busy.Add(transfer.TransferId) : Busy.Remove(transfer.TransferId))
            DeviceDisplay.Current.KeepScreenOn = Busy.Count > 0;
#else
        _ = transfer;
#endif
    }
}
