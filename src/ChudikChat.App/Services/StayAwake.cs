using ChudikChat.App.ViewModels;
#if IOS || MACCATALYST || WINDOWS
using ChudikChat.Core.Transfer;
#endif
#if MACCATALYST
using Foundation;
#endif
#if WINDOWS
using System.Runtime.InteropServices;
#endif

namespace ChudikChat.App.Services;

/// <summary>
/// Не даёт устройству уснуть от бездействия, пока идёт передача.
/// </summary>
/// <remarks>
/// Приём файла система бездействием и считает: ни мыши, ни клавиатуры. Оставленный
/// докачивать MacBook засыпал сам, и передача обрывалась.
///
/// На macOS и Windows не засыпает только система, экран гаснет как обычно. На iPhone
/// держать приходится сам экран: погасший для него — то же сворачивание, и Чудик уходит
/// из сети, — см. <c>OffScreen</c>. На Android здесь делать нечего: замки всё время работы
/// держит <c>ChudikForegroundService</c>.
///
/// Сон по воле человека — закрытую крышку, пункт меню — так не остановить, и севшую
/// батарею тоже. А ноутбук с Modern Standby от батареи снимает запрет сам, минут через пять
/// после того, как должен был уснуть.
///
/// Своё предложение, на которое собеседник ещё не ответил, тоже считается: отвечать ему
/// дают пять минут. Чужое — нет: оно ждёт ответа сколько угодно, и забытый без присмотра
/// компьютер из-за него не уснул бы вовсе.
/// </remarks>
public static class StayAwake
{
#if IOS || MACCATALYST || WINDOWS
    private static readonly HashSet<Guid> Busy = [];
#endif

    /// <summary>Зовётся на каждое изменение передачи, из главного потока.</summary>
    public static void Follow(TransferViewModel transfer)
    {
#if IOS || MACCATALYST || WINDOWS
        var busy = transfer.State == TransferState.Running
            || (transfer.State == TransferState.Offered && !transfer.IsIncoming);

        if (busy ? Busy.Add(transfer.TransferId) : Busy.Remove(transfer.TransferId))
            Hold(Busy.Count > 0);
#else
        _ = transfer;
#endif
    }

#if IOS
    private static void Hold(bool awake) => DeviceDisplay.Current.KeepScreenOn = awake;
#elif MACCATALYST
    // Запрет действует, пока его не сняли. С концом процесса система снимает его сама.
    private static NSObject? _activity;

    private static void Hold(bool awake)
    {
        if (awake)
        {
            // UserInitiated заодно отменяет App Nap: он притормаживает приложение,
            // окна которого не видно. Причина латиницей: её показывает pmset -g assertions,
            // а кириллицу он выводит пустой строкой.
            _activity ??= NSProcessInfo.ProcessInfo.BeginActivity(
                NSActivityOptions.UserInitiated | NSActivityOptions.IdleSystemSleepDisabled,
                "Chudik: file transfer");
        }
        else if (_activity is { } activity)
        {
            _activity = null;
            NSProcessInfo.ProcessInfo.EndActivity(activity);
            activity.Dispose();
        }
    }
#elif WINDOWS
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;

    // Запрет принадлежит потоку, который его поставил, и снять его может только он же.
    // Поэтому Follow и обязан приходить из главного потока.
    private static void Hold(bool awake) =>
        SetThreadExecutionState(awake ? EsContinuous | EsSystemRequired : EsContinuous);

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
#endif
}
