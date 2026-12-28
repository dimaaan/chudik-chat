#if WINDOWS
using System.Runtime.InteropServices;
#endif

namespace ChudikChat.App.Services;

/// <summary>
/// Звук на входящее: сообщение или предложение передачи. Свой, один на всех ОС:
/// любопытное «Уи?» из <c>Resources/Raw/chudik.wav</c>.
/// </summary>
/// <remarks>
/// Голос свой, но решает по-прежнему человек: где система позволяет узнать, что
/// звук уведомлений выключен, Чудик молчит. Это Windows и Android. На iPhone
/// звук глушит выключатель.
///
/// На Android звук идёт мимо уведомлений, и не по лени. Канал
/// <c>chudik-presence</c> из <c>ChudikForegroundService</c> создан с важностью
/// <c>Low</c>, то есть беззвучен по определению, а важность канала Android
/// после создания уже не меняет — на телефонах, где приложение стоит давно,
/// починить это нечем. Заводить второй канал значит завести и вторую запись
/// в шторке, а нужен был звук.
/// </remarks>
public static class NotificationSound
{
    /// <summary>
    /// Пачка сообщений подряд не должна превращаться в очередь звонков.
    /// На Windows перезапуск звука поверх играющего даёт дёрганый обрубок,
    /// на Android — наложение. Одного звука на пачку достаточно: он сообщает,
    /// что пришло новое, а сколько именно — видно на экране.
    ///
    /// Пауза длиннее самого звука, он идёт 0,44 секунды.
    /// </summary>
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(500);

    private static DateTime _lastPlayed = DateTime.MinValue;

    public static void Play()
    {
        var now = DateTime.UtcNow;
        if (now - _lastPlayed < Quiet)
            return;

        _lastPlayed = now;

        try
        {
#if WINDOWS
            // Выключенный в схеме звуков сигнал мгновенного сообщения — прямо
            // высказанное желание молчать: значение есть, но оно пустое.
            using (var chosen = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"AppEvents\Schemes\Apps\.Default\Notification.IM\.Current"))
            {
                if (chosen?.GetValue(null) is "")
                    return;
            }

            // SND_NODEFAULT: не найдя файла, Windows иначе сыграла бы звук по умолчанию.
            PlaySound(
                Path.Combine(AppContext.BaseDirectory, "chudik.wav"),
                IntPtr.Zero,
                SndAsync | SndNoDefault | SndFileName);
#elif ANDROID
            var context = global::Android.App.Application.Context;

            var uri = global::Android.Media.RingtoneManager.GetActualDefaultRingtoneUri(
                context,
                global::Android.Media.RingtoneType.Notification);

            // Звук уведомления может быть выключен совсем — тогда тишина.
            if (uri is null)
                return;

            using var file = context.Assets!.OpenFd("chudik.wav");

            var player = new global::Android.Media.MediaPlayer();
            player.Completion += (_, _) => player.Release();

            // Как уведомление, а не как музыка: своя громкость и беззвучный режим.
            using var attributes = new global::Android.Media.AudioAttributes.Builder()
                .SetUsage(global::Android.Media.AudioUsageKind.Notification)!
                .SetContentType(global::Android.Media.AudioContentType.Sonification)!
                .Build();

            player.SetAudioAttributes(attributes);
            player.SetDataSource(file.FileDescriptor, file.StartOffset, file.Length);
            player.Prepare();
            player.Start();

            // Ссылка держит проигрыватель, пока он играет: иначе его заберёт сборщик мусора.
            _player = player;
#elif MACCATALYST || IOS
            // Экземпляр живёт до конца работы приложения. Освобождать его сразу
            // после запуска нельзя: воспроизведение асинхронное, и звук оборвётся.
            _sound ??= global::AudioToolbox.SystemSound.FromFile(
                global::Foundation.NSBundle.MainBundle.GetUrlForResource("chudik", "wav")!);

            _sound?.PlaySystemSound();
#endif
        }
        catch (Exception)
        {
            // Звук — украшение, и ронять из-за него переписку не за что.
            //
            // Перехват здесь обязателен, а не на всякий случай: движок глотает
            // исключения подписчиков сам, но этот код выполняется уже после
            // перехода в поток UI, и то укрытие сюда не достаёт.
        }
    }

#if WINDOWS
    private const uint SndAsync = 0x0001;
    private const uint SndNoDefault = 0x0002;
    private const uint SndFileName = 0x0002_0000;

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySound(string sound, IntPtr module, uint flags);
#endif

#if ANDROID
    private static global::Android.Media.MediaPlayer? _player;
#elif MACCATALYST || IOS
    private static global::AudioToolbox.SystemSound? _sound;
#endif
}
