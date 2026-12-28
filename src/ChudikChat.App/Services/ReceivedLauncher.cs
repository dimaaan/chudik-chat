#if ANDROID
using Android.Content;
using Android.Provider;
using ChudikChat.App.Platforms.Android;
#elif IOS
using Foundation;
using QuickLook;
using UIKit;
#endif

namespace ChudikChat.App.Services;

/// <summary>
/// Показывает принятое по кнопке «Открыть».
/// </summary>
/// <remarks>
/// На Windows и macOS это папка собеседника в проводнике или Finder. Сам файл там
/// не открывается намеренно: «открыть» присланный .exe или .app значит запустить его,
/// а прислать может кто угодно из той же сети. Проводник вдобавок выделяет принятое:
/// в папке собеседника лежит всё, что он присылал, и искать глазами нужное в сотне
/// фотографий — не дело. Finder так не умеет — NSWorkspace в Mac Catalyst нет.
///
/// На Android одиночный файл открывается сразу — приложением, которое выбрано в системе
/// для его типа. На телефоне «открыть» значит посмотреть, и папка была бы лишним шагом.
/// Принятая папка (их присылают с компьютеров) показывается в «Файлах», а файлы, которые
/// напрямую не открыть, — папкой собеседника там же; подробности в <c>ShownInFolder</c>.
///
/// На iPhone файл открывает системный просмотр поверх Чудика. Другому приложению файл сразу
/// не отдать, а из просмотра его можно и отправить дальше, и сохранить в «Фото». Папка
/// показывается в «Файлах».
///
/// <c>file://</c> на Android не годится ни для того, ни для другого: с Android 7 такой
/// адрес в интенте — это FileUriExposedException. Кнопка так и молчала: ошибка уходила
/// в строку состояния, а её в узкой раскладке с открытой перепиской не видно.
/// </remarks>
public static class ReceivedLauncher
{
    /// <param name="received">Принятый файл или папка — <c>TransferProgress.DestinationPath</c>.</param>
    public static Task OpenAsync(string received)
    {
#if ANDROID
        Open(received);
        return Task.CompletedTask;
#elif WINDOWS
        // Через запятую и в кавычках: так /select понимает пути с пробелами и запятыми.
        System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{received}\"")?.Dispose();
        return Task.CompletedTask;
#elif IOS
        return ShowAsync(received);
#else
        return Launcher.Default.OpenAsync(new Uri($"file://{Path.GetDirectoryName(received)}"));
#endif
    }

#if ANDROID
    private const string ExternalStorageAuthority = "com.android.externalstorage.documents";

    /// <summary>
    /// Типы, которые не открываются напрямую, а сразу показываются в папке.
    /// </summary>
    /// <remarks>
    /// Беда у обоих одна: интент уходит, что-то открывается и тут же закрывается,
    /// и человек не видит ничего — ни файла, ни ошибки.
    ///
    /// application/octet-stream — это незнакомое расширение: так поставщик называет всё,
    /// чего нет в таблице типов. На телефонах с сервисами Google этот тип забирает импорт
    /// карт Google Кошелька.
    ///
    /// .apk ставит только установщик, а он отказывает приложениям без
    /// REQUEST_INSTALL_PACKAGES — у Чудика этого разрешения нет, и заводить его ради
    /// присланного кем угодно из сети не за что. В «Файлах» пакет виден, и поставить его
    /// оттуда человек может сам, со всеми предупреждениями системы.
    /// </remarks>
    private static readonly HashSet<string> ShownInFolder =
    [
        "application/octet-stream",
        "application/vnd.android.package-archive",
    ];

    /// <remarks>
    /// Каждая следующая попытка — на случай, когда не вышла предыдущая. Файл напрямую
    /// не открыть или нечем — показываем его папку, то есть папку собеседника: в «Файлах»
    /// его хотя бы видно, и там же им можно поделиться. Папку так не открыть — она вне
    /// основного хранилища или «Файлы» заменены чем-то, что таких адресов не понимает, —
    /// показываем «Загрузки» целиком, штатным интентом DownloadManager. Не вышло и это —
    /// исключение уходит наверх, в строку состояния.
    ///
    /// Вид передачи до кнопки не доезжает, поэтому файл это или папка, спрашиваем у диска.
    /// </remarks>
    private static void Open(string received)
    {
        var isFile = File.Exists(received);

        if (isFile && FileIntent(received) is { } view && TryStart(view))
            return;

        var shown = isFile ? Path.GetDirectoryName(received) : received;
        if (shown is not null && FolderIntent(shown) is { } folder && TryStart(folder))
            return;

        Start(new Intent(global::Android.App.DownloadManager.ActionViewDownloads));
    }

    private static Intent? FileIntent(string path)
    {
        var context = global::Android.App.Application.Context;

        global::Android.Net.Uri? uri;
        try
        {
            uri = AndroidX.Core.Content.FileProvider.GetUriForFile(
                context, ReceivedFilesProvider.Authority, new Java.IO.File(path));
        }
        catch (Java.Lang.IllegalArgumentException)
        {
            // Файл вне путей из received_paths.xml.
            return null;
        }

        if (uri is null)
            return null;

        // Тип называет сам поставщик, по расширению.
        var type = context.ContentResolver?.GetType(uri);
        if (type is null || ShownInFolder.Contains(type))
            return null;

        return new Intent(Intent.ActionView)
            .SetDataAndType(uri, type)
            .AddFlags(ActivityFlags.GrantReadUriPermission);
    }

    /// <summary>
    /// Папка как документ ExternalStorageProvider — того поставщика, через которого
    /// «Файлы» и видят общее хранилище. null, если она лежит вне основного хранилища.
    /// </summary>
    /// <remarks>
    /// Идентификатор документа — «primary:» и путь от корня хранилища, того же каталога,
    /// от которого отсчитаны «Загрузки» в <see cref="PlatformEnvironment.DownloadRoot"/>.
    /// Разрешений нам на это не нужно: читать папку будут «Файлы», у них доступ свой.
    /// </remarks>
    private static Intent? FolderIntent(string path)
    {
        var storage = global::Android.OS.Environment.ExternalStorageDirectory?.AbsolutePath;
        if (string.IsNullOrEmpty(storage))
            return null;

        var relative = Path.GetRelativePath(storage, path);
        if (relative == "." || relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            return null;

        var uri = DocumentsContract.BuildDocumentUri(ExternalStorageAuthority, $"primary:{relative}");
        return new Intent(Intent.ActionView)
            .SetDataAndType(uri, DocumentsContract.Document.MimeTypeDir);
    }

    private static bool TryStart(Intent intent)
    {
        try
        {
            Start(intent);
            return true;
        }
        catch (ActivityNotFoundException)
        {
            return false;
        }
    }

    /// <remarks>
    /// Из текущей активности, если она есть: тогда открытое встаёт поверх Чудика,
    /// и «Назад» возвращает к переписке. Без активности запуск из контекста
    /// приложения требует нового task.
    /// </remarks>
    private static void Start(Intent intent)
    {
        if (Microsoft.Maui.ApplicationModel.Platform.CurrentActivity is { } activity)
        {
            activity.StartActivity(intent);
            return;
        }

        intent.AddFlags(ActivityFlags.NewTask);
        global::Android.App.Application.Context.StartActivity(intent);
    }
#endif

#if IOS
    /// <remarks>
    /// Принятый файл могли уже удалить или переложить в «Файлах» — тогда показываем там
    /// папку собеседника.
    /// </remarks>
    private static Task ShowAsync(string received)
    {
        if (!File.Exists(received))
            return ShowFolderAsync(Directory.Exists(received) ? received : Path.GetDirectoryName(received)!);

        var screen = Microsoft.Maui.ApplicationModel.Platform.GetCurrentUIViewController()
            ?? throw new InvalidOperationException("нет экрана, на котором показать файл");

        var preview = new QLPreviewController { DataSource = new SingleFile(received) };
        return screen.PresentViewControllerAsync(preview, animated: true);
    }

    /// <summary>
    /// Открывает папку Чудика в «Файлах».
    /// </summary>
    /// <remarks>
    /// Схема shareddocuments принадлежит «Файлам», и Apple её не описывает. Другого способа
    /// показать свою папку у приложения нет, а пропадёт схема — будет ошибка, а не молчание.
    /// </remarks>
    private static async Task ShowFolderAsync(string folder)
    {
        var address = NSUrl.CreateFileUrl(folder, isDir: true).AbsoluteString;
        var url = new NSUrl(address!.Replace("file://", "shareddocuments://", StringComparison.Ordinal));

        if (!await UIApplication.SharedApplication.OpenUrlAsync(url, new UIApplicationOpenUrlOptions()))
            throw new InvalidOperationException("«Файлы» не открылись");
    }

    private sealed class SingleFile(string path) : QLPreviewControllerDataSource
    {
        public override nint PreviewItemCount(QLPreviewController controller) => 1;

        public override IQLPreviewItem GetPreviewItem(QLPreviewController controller, nint index) =>
            NSUrl.FromFilename(path);
    }
#endif
}
