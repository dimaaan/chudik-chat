using ChudikChat.App.Services;
using ChudikChat.App.ViewModels;
using UIKit;

namespace ChudikChat.App.Platforms.iOS;

/// <summary>
/// Уводит Чудика из сети, когда его свернули, и возвращает, когда он снова на экране.
/// </summary>
/// <remarks>
/// Свёрнутое приложение iOS замораживает целиком, и службы переднего плана, как на Android,
/// у неё нет. Замороженный Чудик оставался бы у соседей в списке, а их сообщения уходили бы
/// в порт, за которым никого нет. Поэтому он прощается сам, пока ещё может.
///
/// Прощается не сразу: заглянуть в другое приложение и вернуться не должно обрывать передачу.
///
/// Закрытое окно движок не гасит, в отличие от остальных платформ. iOS вправе забрать у свёрнутого
/// приложения окно и потом создать новое, а процесс и движок в нём всё те же.
///
/// Все методы зовутся в главном потоке, поэтому замков здесь нет.
/// </remarks>
public sealed class OffScreen(ChatSession session, MainViewModel model)
{
    /// <summary>
    /// Сколько остаёмся в сети после сворачивания. iOS даёт на это около тридцати секунд,
    /// и запас нужен на прощание.
    /// </summary>
    private static readonly TimeSpan Linger = TimeSpan.FromSeconds(25);

    /// <summary>Сколько держим главный поток, когда время уже вышло, а мы ещё не попрощались.</summary>
    private static readonly TimeSpan LastCall = TimeSpan.FromSeconds(1);

    /// <summary>Отсчёт до ухода из сети. null — Чудик на экране или уже ушёл.</summary>
    private CancellationTokenSource? _leaving;

    public void Watch(Window window)
    {
        window.Stopped += (_, _) => Leave();
        window.Activated += (_, _) => Return();
        window.Destroying += (_, _) => LeaveNow();
    }

    private async void Leave()
    {
        _leaving?.Cancel();

        using var leaving = new CancellationTokenSource();
        _leaving = leaving;

        var app = UIApplication.SharedApplication;
        var background = UIApplication.BackgroundTaskInvalid;

        try
        {
            // Просьба к iOS не замораживать нас сразу. Время она отпускает по своему усмотрению,
            // и если выйдет раньше отсчёта, предупредит — тогда уходим немедленно.
            background = app.BeginBackgroundTask("Чудик в сети", () =>
            {
                LeaveNow();
                EndBackground();
            });

            if (background != UIApplication.BackgroundTaskInvalid)
                await Task.Delay(Linger, leaving.Token);

            // Вернуться могли и в тот самый миг, когда отсчёт закончился.
            if (!leaving.IsCancellationRequested)
                await session.Engine.SuspendAsync();
        }
        catch (Exception)
        {
            // Обычно это отмена: вернулись раньше, и уходить незачем. А неудавшееся прощание
            // ронять Чудика не должно, соседи поймут и по молчанию.
        }
        finally
        {
            if (_leaving == leaving)
                _leaving = null;

            EndBackground();
        }

        // Обязательно: за незаконченную просьбу iOS завершает приложение.
        void EndBackground()
        {
            if (background == UIApplication.BackgroundTaskInvalid)
                return;

            app.EndBackgroundTask(background);
            background = UIApplication.BackgroundTaskInvalid;
        }
    }

    /// <summary>
    /// Уходит из сети, не отпуская главный поток: как только он освободится, iOS нас остановит.
    /// </summary>
    private void LeaveNow()
    {
        _leaving?.Cancel();

        try
        {
            Task.Run(session.Engine.SuspendAsync).Wait(LastCall);
        }
        catch (AggregateException)
        {
            // Не попрощались — соседи поймут по молчанию.
        }
    }

    /// <remarks>
    /// Сюда приводит не только возвращение, но и первый запуск, и любое окно iOS, закрытое
    /// поверх Чудика. Среди них главное — разрешение на локальную сеть: пока оно на экране,
    /// отправлять iOS не даёт. Поэтому, даже если из сети не уходили, оглядываемся заново.
    /// Вернувшийся в сеть оглядится сам.
    /// </remarks>
    private async void Return()
    {
        _leaving?.Cancel();

        try
        {
            if (await session.Engine.ResumeAsync())
                model.ShowPort();
            else
                await session.Engine.LookAroundAsync();
        }
        catch (Exception e)
        {
            model.Status = $"не удалось вернуться в сеть: {e.Message}";
        }
    }
}
