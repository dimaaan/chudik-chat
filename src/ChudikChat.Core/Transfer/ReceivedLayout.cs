namespace ChudikChat.Core.Transfer;

/// <summary>
/// Раскладка принятого: всё от одного собеседника лежит в одной папке, названной его именем.
/// </summary>
/// <remarks>
/// Раньше папка заводилась на каждую передачу, а с телефона каждый файл уходит отдельной
/// передачей — двадцать фотографий превращались в двадцать папок с одним файлом.
///
/// Гарантии <see cref="TransferReceiver"/> от этого не слабеют: передача по-прежнему
/// принимается в свежую пустую папку, только промежуточную, и уже из неё целиком
/// переносится к остальному. Совпало имя — принятое получает номер, а то, что уже лежало,
/// не трогается.
/// </remarks>
internal static class ReceivedLayout
{
    /// <summary>
    /// Под ней выбирается свободное имя и делается перенос: порознь они гонку не выдерживают.
    /// </summary>
    /// <remarks>
    /// Одна на процесс, а не на папку: перенос — это переименование, ждать под ней нечего.
    /// </remarks>
    private static readonly Lock Placing = new();

    /// <summary>Папка собеседника внутри <paramref name="root"/>.</summary>
    public static string PeerFolder(string root, string peerName) =>
        Path.Combine(root, PathSanitizer.ToSafeFolderName(peerName));

    /// <summary>
    /// Промежуточная папка передачи — «имя.хвост.part» внутри папки собеседника.
    /// </summary>
    /// <remarks>
    /// Рядом с остальным, а не где-то в стороне: перенос внутри одной папки — это
    /// переименование, мгновенное и без копирования. А если приложение умрёт посреди
    /// передачи, недоделанное останется на виду, с понятным именем, а не копится
    /// в скрытом углу.
    /// </remarks>
    public static string CreateStaging(string peerFolder, string rootName)
    {
        var safeName = PathSanitizer.ToSafeFolderName(rootName, "приём");
        var unique = Guid.NewGuid().ToString("N")[..8];

        var path = Path.Combine(peerFolder, $"{safeName}.{unique}.part");
        Directory.CreateDirectory(PathSanitizer.ForFileSystem(path));
        return path;
    }

    /// <summary>
    /// Переносит принятое из промежуточной папки в папку собеседника и убирает промежуточную.
    /// Возвращает, куда легло принятое: сам файл или папку.
    /// </summary>
    /// <remarks>
    /// Честный отправитель присылает одну вершину — файл или папку под именем из сводки.
    /// Если вершин несколько, переносится каждая, а возвращается папка собеседника.
    /// </remarks>
    public static string Settle(string staging, string peerFolder)
    {
        var placed = new List<string>();

        foreach (var entry in Directory.GetFileSystemEntries(PathSanitizer.ForFileSystem(staging)))
        {
            var source = Path.Combine(staging, Path.GetFileName(entry));
            placed.Add(MoveToFreeName(source, peerFolder, Directory.Exists(entry)));
        }

        Directory.Delete(PathSanitizer.ForFileSystem(staging));

        return placed.Count == 1 ? placed[0] : peerFolder;
    }

    /// <summary>
    /// «отчёт (1).pdf», «отчёт (2).pdf» — так, как называет копии проводник.
    /// У файла номер встаёт перед расширением, у папки — в конец имени.
    /// </summary>
    public static string NumberedName(string name, int number, bool isDirectory)
    {
        var extension = isDirectory ? "" : Path.GetExtension(name);

        // У «.gitignore» расширение — это всё имя, и номер перед ним дал бы « (1).gitignore».
        if (extension.Length == name.Length)
            extension = "";

        return $"{name[..^extension.Length]} ({number}){extension}";
    }

    /// <remarks>
    /// Полагаться на отказ самого переноса нельзя. На Unix File.Move без перезаписи сначала
    /// смотрит, есть ли файл, а потом зовёт rename, который молча замещает занявшего имя
    /// в промежутке; Directory.Move так же замещает пустую папку. С телефона файлы идут
    /// параллельными передачами, и из двух тёзок оставался один. Поэтому — блокировка.
    ///
    /// От других процессов она не защищает: на Unix остаётся крошечное окно между проверкой
    /// и rename, если то же имя в тот же миг займёт кто-то посторонний.
    /// </remarks>
    private static string MoveToFreeName(string source, string folder, bool isDirectory)
    {
        lock (Placing)
            return MoveToFreeNameLocked(source, folder, isDirectory);
    }

    private static string MoveToFreeNameLocked(string source, string folder, bool isDirectory)
    {
        var name = Path.GetFileName(source);
        var number = 0;

        while (true)
        {
            var target = Path.Combine(folder, number == 0 ? name : NumberedName(name, number, isDirectory));
            number++;

            if (Exists(target))
                continue;

            try
            {
                if (isDirectory)
                    Directory.Move(PathSanitizer.ForFileSystem(source), PathSanitizer.ForFileSystem(target));
                else
                    File.Move(PathSanitizer.ForFileSystem(source), PathSanitizer.ForFileSystem(target), overwrite: false);

                return target;
            }
            catch (IOException) when (Exists(target))
            {
                // Имя между проверкой и переносом занял другой процесс, и система
                // это заметила. Берём следующее.
            }
        }
    }

    private static bool Exists(string path)
    {
        var native = PathSanitizer.ForFileSystem(path);
        return File.Exists(native) || Directory.Exists(native);
    }
}
