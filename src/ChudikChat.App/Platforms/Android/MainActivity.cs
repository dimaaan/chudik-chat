using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using ChudikChat.App.Platforms.Android;
using ChudikChat.App.ViewModels;

namespace ChudikChat.App;

/// <remarks>
/// SingleTask, а не SingleTop из шаблона MAUI, — ради «Поделиться». Чужое приложение
/// запускает получателя в своей задаче, и при SingleTop там родилась бы вторая активити
/// Чудика, а с ней второе окно MAUI вокруг той же единственной главной страницы. Закрой
/// человек её «Назад» — уничтожение окна рассылает прощание и гасит движок, то есть
/// Чудик выходил бы из сети из-за того, что им поделились фотографией. SingleTask
/// доставляет «Поделиться» в ту активити, что уже есть, через OnNewIntent.
///
/// Заодно право на чтение присланных адресов достаётся ей же — той, что живёт всё время
/// работы приложения, — и файл можно прочитать через минуты, когда собеседник наконец
/// нажмёт «Принять».
/// </remarks>
[Activity(
    Theme = "@style/Maui.SplashTheme",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleTask,
    ConfigurationChanges = ConfigChanges.ScreenSize
        | ConfigChanges.Orientation
        | ConfigChanges.UiMode
        | ConfigChanges.ScreenLayout
        | ConfigChanges.SmallestScreenSize
        | ConfigChanges.Density)]
[IntentFilter(
    new[] { Intent.ActionSend, Intent.ActionSendMultiple },
    Categories = new[] { Intent.CategoryDefault },
    DataMimeType = "*/*")]
public class MainActivity : MauiAppCompatActivity
{
    /// <summary>Пришло «Поделиться»: вернувшись на экран, показать главную страницу.</summary>
    private bool _showMainOnResume;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        // Пересозданная активити получает тот же интент, с которым её открыли впервые.
        // Им уже поделились, и второй раз предлагать то же самое незачем.
        if (savedInstanceState is null)
            TakeShare(Intent);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        TakeShare(intent);
    }

    protected override async void OnResume()
    {
        base.OnResume();

        if (_showMainOnResume)
        {
            _showMainOnResume = false;
            await ShowMainPageAsync();
        }

        // Службу запускаем, пока приложение на виду: с Android 14 запуск службы
        // переднего плана из фона ограничен.
        try
        {
            await EnsureNotificationPermissionAsync();
            ChudikForegroundService.Start(this);
        }
        catch (Exception)
        {
            // Без службы приложение всё равно работает, пока открыто.
        }
    }

    protected override void OnDestroy()
    {
        try
        {
            ChudikForegroundService.Stop(this);
        }
        catch (Exception)
        {
            // Уходим в любом случае.
        }

        base.OnDestroy();
    }

    /// <summary>Отдаёт то, чем поделились, главной модели — кому отправить, выберет человек.</summary>
    private void TakeShare(Intent? intent)
    {
        if (ShareIntent.Read(this, intent) is not { } share)
            return;

        IPlatformApplication.Current?.Services.GetService<MainViewModel>()?.AcceptShare(share);
        _showMainOnResume = true;
    }

    /// <summary>
    /// Снимает страницы поверх главной — сейчас это «О программе».
    /// </summary>
    /// <remarks>
    /// Иначе поделившийся из галереи вернулся бы в Чудика на «О программе»: плашка
    /// с вопросом «кому» и список, из которого выбирают, остались бы под ней.
    ///
    /// Из OnResume, а не прямо из OnNewIntent: интент приходит, пока активити ещё
    /// не возобновлена, а на Android 8 — и вовсе в остановленную, с уже сохранённым
    /// состоянием. Переходы Shell на Android — транзакции фрагментов, и после
    /// сохранения состояния они бросают IllegalStateException.
    /// </remarks>
    private static async Task ShowMainPageAsync()
    {
        try
        {
            if (Shell.Current is { Navigation.NavigationStack.Count: > 1 } shell)
                await shell.Navigation.PopToRootAsync(animated: false);
        }
        catch (Exception)
        {
            // Не вышло — «Назад» вернёт к плашке и так.
        }
    }

    /// <summary>
    /// С API 33 уведомление без разрешения просто не показывается: служба работает,
    /// а пользователь видит приложение как зависшее и убивает его.
    /// </summary>
    private static async Task EnsureNotificationPermissionAsync()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33))
            return;

        var status = await Permissions.CheckStatusAsync<Permissions.PostNotifications>();
        if (status != PermissionStatus.Granted)
            await Permissions.RequestAsync<Permissions.PostNotifications>();
    }
}
