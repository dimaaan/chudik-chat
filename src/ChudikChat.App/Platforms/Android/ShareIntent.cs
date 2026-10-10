using Android.Content;
using AndroidX.Core.App;
using ChudikChat.App.Services;
using ChudikChat.Core.Transfer;

namespace ChudikChat.App.Platforms.Android;

/// <summary>
/// Разбирает интент «Поделиться» — ACTION_SEND и ACTION_SEND_MULTIPLE от другого приложения.
/// </summary>
/// <remarks>
/// Разбор доверен ShareCompat.IntentReader: один файл и несколько лежат в EXTRA_STREAM
/// по-разному, а достаётся он с Android 13 другим методом, чем до него. Право на чтение
/// система выдаёт по ClipData, куда сама же переносит EXTRA_STREAM перед запуском, — сам
/// EXTRA_STREAM при этом остаётся на месте, так что читать его можно смело.
/// </remarks>
public static class ShareIntent
{
    /// <returns>null, если интент не «Поделиться» или делиться в нём нечем.</returns>
    public static IncomingShare? Read(Context context, Intent? intent)
    {
        if (intent is null)
            return null;

        // Из «Недавних» задача перезапускается тем интентом, с которого началась, —
        // то есть тем же «Поделиться», только права на его адреса к этому времени отозваны.
        if (intent.Flags.HasFlag(ActivityFlags.LaunchedFromHistory))
            return null;

        var reader = new ShareCompat.IntentReader(context, intent);
        if (!reader.IsShareIntent)
            return null;

        var files = new List<ITransferSource>();

        for (var i = 0; i < reader.StreamCount; i++)
        {
            // Только content://. Адрес file:// чужое приложение с Android 7 передать не может,
            // а пришедший всё-таки читался бы нашими собственными правами — в том числе
            // из нашей же закрытой папки.
            if (reader.GetStream(i) is { Scheme: ContentResolver.SchemeContent } uri)
                files.Add(SharedContentSource.From(uri));
        }

        var text = reader.Text?.Trim();
        if (string.IsNullOrEmpty(text))
            text = null;

        return files.Count == 0 && text is null ? null : new IncomingShare(files, text);
    }
}
