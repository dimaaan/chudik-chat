#if MACCATALYST
using System.Runtime.InteropServices;
#endif

namespace ChudikChat.App.Services;

/// <summary>
/// Места, где платформы расходятся достаточно, чтобы это нельзя было спрятать в ядре.
/// </summary>
public static class PlatformEnvironment
{
    /// <summary>
    /// Имя устройства. На Android <see cref="Environment.MachineName"/> возвращает
    /// «localhost», поэтому имя берётся из системных настроек.
    /// </summary>
    /// <remarks>
    /// iPhone имя из настроек не отдаёт: с iOS 16 каждый зовётся просто «iPhone», а настоящее
    /// Apple открывает приложениям по отдельному разрешению. Два тёзки в одном списке — не только
    /// неудобство: по имени и системе к вернувшемуся собеседнику возвращается его переписка,
    /// и она досталась бы чужому телефону. Поэтому к имени приписан хвост идентификатора —
    /// он один и тот же, пока Чудика не удалят. А назвался человек сам — помним его имя.
    /// </remarks>
    public static string DeviceName()
    {
#if ANDROID
        var resolver = Android.App.Application.Context.ContentResolver;

        var name = resolver is null
            ? null
            : Android.Provider.Settings.Global.GetString(resolver, "device_name")
              ?? Android.Provider.Settings.Secure.GetString(resolver, "bluetooth_name");

        return string.IsNullOrWhiteSpace(name) ? Android.OS.Build.Model ?? "Android" : name;
#elif IOS
        var chosen = Preferences.Default.Get(NameKey, string.Empty);
        if (chosen.Length > 0)
            return chosen;

        var device = UIKit.UIDevice.CurrentDevice;
        if (device.Name != device.Model || device.IdentifierForVendor is not { } id)
            return device.Name;

        return $"{device.Name} {id.AsString()[^4..]}";
#else
        return Environment.MachineName;
#endif
    }

    /// <summary>
    /// Запоминает имя, которым человек назвался сам. Нужно только iPhone: на остальных
    /// платформах при следующем запуске имя снова подскажет система.
    /// </summary>
    public static void RememberName(string name)
    {
#if IOS
        Preferences.Default.Set(NameKey, name);
#else
        _ = name;
#endif
    }

#if IOS
    private const string NameKey = "name";
#endif

    /// <summary>
    /// Куда складывать принятое.
    /// </summary>
    /// <remarks>
    /// На Android это общие «Загрузки», Download/ChudikChat. Раньше была папка
    /// приложения во внешнем хранилище, но с Android 11 файловые менеджеры в Android/data
    /// не заходят, и принятое лежало там, где его не достать. Цена — файлы переживают
    /// удаление приложения, как и положено скачанному.
    ///
    /// С Android 11 писать в Download/ обычными путями System.IO можно без разрешений.
    /// На 8–10 нужно WRITE_EXTERNAL_STORAGE, и спрашивается оно не здесь, а в
    /// <see cref="EnsureWritableAsync"/>, в момент приёма.
    ///
    /// На Mac Catalyst домашнюю папку приходится добывать отдельно: подробности
    /// в <c>HomeOutsideContainer</c>.
    ///
    /// На iPhone общих «Загрузок» нет. Есть папка документов самого приложения, и в «Файлах»
    /// её видно как «На iPhone» → «Чудик»: за это отвечают два ключа в конце Info.plist.
    /// Вместе с приложением исчезает и она.
    /// </remarks>
    public static string DownloadRoot()
    {
#if ANDROID
        return PublicDownloadRoot() ?? PrivateDownloadRoot();
#elif MACCATALYST
        var profile = HomeOutsideContainer() ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(profile, "Downloads", "ChudikChat");
#elif IOS
        return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
#else
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(profile, "Downloads", "ChudikChat");
#endif
    }

    /// <summary>
    /// Папка для принятого словами: так её называет вопрос «Сохранить в …?».
    /// </summary>
    /// <remarks>
    /// Везде это сам путь, по нему папку и находят. На iPhone путь ничего не скажет —
    /// /var/mobile/Containers/… с длинным номером, — и вместо него дорога через «Файлы».
    /// </remarks>
    public static string DescribeRoot(string root)
    {
#if IOS
        _ = root;
        return "«Файлы» → «На iPhone» → «Чудик»";
#else
        return root;
#endif
    }

    /// <summary>
    /// Проверяет, что в <paramref name="root"/> можно писать, и возвращает, куда писать
    /// на самом деле. Вызывается, когда человек уже нажал «Принять».
    /// </summary>
    /// <remarks>
    /// Нужно только Android 8–10: там «Загрузки» закрыты без WRITE_EXTERNAL_STORAGE.
    /// Спрашиваем в момент приёма, а не при запуске: так понятно, зачем разрешение.
    /// Отказали — принимаем в папку приложения, а не отклоняем передачу.
    /// </remarks>
    public static Task<string> EnsureWritableAsync(string root)
    {
#if ANDROID
        return OperatingSystem.IsAndroidVersionAtLeast(30) || root == PrivateDownloadRoot()
            ? Task.FromResult(root)
            : RequestStorageAsync(root);
#else
        return Task.FromResult(root);
#endif
    }

#if ANDROID
    private static async Task<string> RequestStorageAsync(string root)
    {
        try
        {
            var status = await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                var current = await Permissions.CheckStatusAsync<Permissions.StorageWrite>();
                return current == PermissionStatus.Granted
                    ? current
                    : await Permissions.RequestAsync<Permissions.StorageWrite>();
            });

            if (status == PermissionStatus.Granted)
                return root;
        }
        catch (Exception)
        {
            // Нет активности, чтобы спросить, — значит, как при отказе.
        }

        return PrivateDownloadRoot();
    }

    /// <summary>Download/ChudikChat в общем хранилище. null, если хранилище недоступно.</summary>
    private static string? PublicDownloadRoot()
    {
        // В документации Android метод устаревший ради scoped storage, но путь
        // возвращает верный, а прямая запись в Download/ с Android 11 как раз разрешена.
        var downloads = Android.OS.Environment.GetExternalStoragePublicDirectory(
            Android.OS.Environment.DirectoryDownloads!)?.AbsolutePath;

        return downloads is null ? null : Path.Combine(downloads, "ChudikChat");
    }

    /// <summary>Папка приложения во внешнем хранилище: пишется без разрешений на любой версии.</summary>
    private static string PrivateDownloadRoot()
    {
        var external = Android.App.Application.Context.GetExternalFilesDir(null)?.AbsolutePath;
        var root = external ?? FileSystem.AppDataDirectory;
        return Path.Combine(root, "Принято");
    }
#endif

#if MACCATALYST
    /// <summary>
    /// Настоящая домашняя папка пользователя, /Users/имя — в обход контейнера.
    /// Возвращает null, если добыть её не удалось.
    /// </summary>
    /// <remarks>
    /// <see cref="Environment.SpecialFolder.UserProfile"/> под Mac Catalyst — это
    /// NSHomeDirectory(), то есть контейнер приложения:
    /// ~/Library/Containers/com.chudik.chat/Data. Контейнер Catalyst выдаёт всем
    /// приложениям, а не только песочным, поэтому отсутствие
    /// com.apple.security.app-sandbox ничего не меняет — принятые файлы уезжали бы
    /// туда, где пользователь их в Finder не найдёт.
    ///
    /// getpwuid читает запись в базе учётных записей и отдаёт pw_dir: путь мимо
    /// контейнера. Это штатный способ, а не обход защиты — прав он не добавляет.
    /// Если macOS попросит разрешение на «Загрузки», это ожидаемо и правильно.
    /// </remarks>
    private static string? HomeOutsideContainer()
    {
        try
        {
            var entry = getpwuid(getuid());
            if (entry == IntPtr.Zero)
                return null;

            var record = Marshal.PtrToStructure<PasswordEntry>(entry);
            var home = Marshal.PtrToStringUTF8(record.Directory);

            // Пустой или относительный путь означал бы, что раскладка struct passwd
            // разъехалась с нашей. Лучше вернуться к контейнеру, чем писать наугад.
            return home is not null && Path.IsPathRooted(home) && Directory.Exists(home)
                ? home
                : null;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Раскладка struct passwd из pwd.h, 64-битная Darwin. Поля после
    /// <see cref="Directory"/> не нужны, но описаны: так видно, что смещение
    /// взято из заголовка, а не подобрано.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PasswordEntry
    {
        public IntPtr Name;
        public IntPtr Password;
        public uint UserId;
        public uint GroupId;
        public nint PasswordChange;
        public IntPtr Class;
        public IntPtr Gecos;
        public IntPtr Directory;
        public IntPtr Shell;
        public nint Expire;
        public uint Fields;
    }

    // DllImport, а не LibraryImport: генератор последнего требует AllowUnsafeBlocks
    // на весь проект, а включать небезопасный код ради двух вызовов в libc — перебор.
    [DllImport("libc")]
    private static extern IntPtr getpwuid(uint uid);

    [DllImport("libc")]
    private static extern uint getuid();
#endif

    /// <summary>
    /// Можно ли отправлять папки. На Android — нет: обход дерева там требует SAF. На iPhone
    /// тоже нет: папка из «Файлов» лежит вне песочницы, и просто по пути её не прочесть.
    /// </summary>
    public static bool CanSendFolders =>
#if ANDROID || IOS
        false;
#else
        true;
#endif
}
