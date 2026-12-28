using System.Windows.Input;

namespace ChudikChat.App.Services;

/// <summary>
/// Enter в поле сообщения отправляет, Shift+Enter переносит строку — как
/// в настольных мессенджерах.
/// </summary>
/// <remarks>
/// Поле многострочное, а у многострочного поля Enter — перевод строки, и
/// ReturnCommand, которым отправлял прежний однострочный Entry, у Editor нет.
/// Поэтому клавишу приходится перехватывать на нативном виде.
///
/// На Windows — PreviewKeyDown: он приходит раньше, чем TextBox вставит перевод
/// строки, и Handled здесь эту вставку отменяет.
///
/// На остальных платформах метод ничего не делает. На Android и iPhone так и задумано:
/// Enter экранной клавиатуры переносит строку, как принято в мессенджерах
/// на телефоне, а отправляет кнопка. На macOS это пока недоделка: перехват
/// Return там — нативный код под UIKit, а его без Мака под рукой ни собрать,
/// ни проверить. До тех пор и там отправляет кнопка.
/// </remarks>
public static class SendOnEnter
{
    public static void Attach(Editor editor, ICommand send)
    {
#if WINDOWS
        if (editor.Handler?.PlatformView is not Microsoft.UI.Xaml.Controls.TextBox native)
            return;

        native.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != global::Windows.System.VirtualKey.Enter || IsShiftDown())
                return;

            // Перевод строки гасим, даже если отправлять нечего или предыдущее
            // сообщение ещё в пути: Enter без Shift строку не переносит никогда.
            e.Handled = true;

            if (send.CanExecute(null))
                send.Execute(null);
        };
#else
        _ = editor;
        _ = send;
#endif
    }

#if WINDOWS
    private static bool IsShiftDown() =>
        Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(global::Windows.System.VirtualKey.Shift)
            .HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down);
#endif
}
