using System.Collections.ObjectModel;
using ChudikChat.Core.Model;
using ChudikChat.Core.Transfer;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ChudikChat.App.ViewModels;

/// <summary>
/// Собеседник и вся переписка с ним. Всё — только в памяти: закрыли приложение, и ничего не осталось.
/// </summary>
public partial class PeerViewModel : ObservableObject
{
    /// <summary>Потолок истории в памяти. Старое вытесняется, на диск не попадает ничего.</summary>
    public const int MaxMessages = 500;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Initials))]
    [NotifyPropertyChangedFor(nameof(OfflineNotice))]
    public partial string DisplayName { get; set; } = DeviceNames.Fallback;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    public partial string Address { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnread))]
    public partial int UnreadCount { get; set; }

    /// <summary>
    /// Собеседник в сети. Гаснет, когда движок сообщил об уходе, — но строка
    /// остаётся, если с собеседником есть переписка.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOffline))]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(OfflineNotice))]
    public partial bool IsOnline { get; set; } = true;

    /// <summary>Картинка учётной записи собеседника. null — показываем кружок с буквой.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAvatar))]
    public partial ImageSource? Avatar { get; set; }

    /// <summary>
    /// Операционная система собеседника. Unknown — иконки в строке нет.
    /// </summary>
    /// <remarks>
    /// Возни с отпечатком, как у картинки, здесь не требуется: генератор сравнивает
    /// новое значение со старым, и присвоение того же самого уведомления не поднимает.
    /// А приходит оно часто — объявления идут каждые четыре секунды.
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWindows))]
    [NotifyPropertyChangedFor(nameof(IsApple))]
    [NotifyPropertyChangedFor(nameof(IsAndroid))]
    public partial PeerPlatform Platform { get; set; } = PeerPlatform.Unknown;

    /// <summary>
    /// С собеседником идёт передача: предложенная и ещё не решённая или уже начатая.
    /// Фон его строки в списке тогда заливается на <see cref="TransferFraction"/>.
    /// </summary>
    /// <remarks>
    /// В узкой раскладке переписка и список не видны вместе, и из списка было
    /// не понять, идёт ли что-нибудь сейчас: строки передач живут только в переписке.
    /// </remarks>
    [ObservableProperty]
    public partial bool IsTransferring { get; private set; }

    /// <summary>Доля пройденного по передачам из сводки, по байтам.</summary>
    [ObservableProperty]
    public partial double TransferFraction { get; private set; }

    /// <summary>
    /// Среди строк передач есть законченные: дошедшие, отклонённые, отменённые
    /// или сорвавшиеся. Тогда над строками стоит «Закрыть».
    /// </summary>
    [ObservableProperty]
    public partial bool HasFinishedTransfers { get; private set; }

    /// <summary>
    /// Кто это в терминах движка.
    /// </summary>
    /// <remarks>
    /// Не <c>init</c>, и это намеренно. Идентификатор пира живёт ровно столько,
    /// сколько его процесс: закрыл собеседник Чудика и открыл заново — с точки
    /// зрения протокола это другой пир. А для человека — тот же, и строку
    /// с перепиской он ожидает увидеть на прежнем месте. Поэтому строка
    /// переживает идентификатор и при возвращении получает новый.
    ///
    /// Не наблюдаемое: на экране его нет, а меняется он под присмотром
    /// <c>MainViewModel</c>, который заодно правит и свою таблицу.
    /// </remarks>
    public required PeerId Id { get; set; }

    public ObservableCollection<MessageViewModel> Messages { get; } = [];

    public ObservableCollection<TransferViewModel> Transfers { get; } = [];

    public bool HasUnread => UnreadCount > 0;

    public bool HasAvatar => Avatar is not null;

    public bool IsOffline => !IsOnline;

    /// <summary>
    /// Вторая строка в списке: адрес, пока собеседник в сети, и приговор, когда ушёл.
    /// </summary>
    /// <remarks>
    /// Одна подпись, а не две переключаемых: у неё уже настроено усечение хвоста,
    /// и второй пришлось бы настраивать так же — ради текста, который никогда
    /// не показывается вместе с первым.
    /// </remarks>
    public string StatusText => IsOnline ? Address : "не в сети";

    /// <summary>Надпись вместо поля ввода у ушедшего собеседника.</summary>
    /// <remarks>
    /// С именем, потому что в области переписки его больше негде прочитать:
    /// шапки у неё на настольной раскладке нет вовсе.
    /// </remarks>
    public string OfflineNotice => $"{DisplayName} не в сети — сообщение не дойдёт";

    // Три отдельных признака, а не один преобразователь: в шаблоне строки лежат
    // три фигуры внахлёст, и каждой нужна своя привязка к видимости.
    public bool IsWindows => Platform == PeerPlatform.Windows;

    /// <summary>Mac или iPhone: значок у них один, яблоко.</summary>
    public bool IsApple => Platform is PeerPlatform.MacOs or PeerPlatform.Ios;

    public bool IsAndroid => Platform == PeerPlatform.Android;

    /// <summary>
    /// Отпечаток показываемой сейчас картинки. Не наблюдаемое: на экране его нет,
    /// он нужен только чтобы понять, изменилось ли что-нибудь.
    /// </summary>
    private string? _avatarTag;

    public string Initials
    {
        get
        {
            var trimmed = DisplayName.Trim();
            return trimmed.Length == 0 ? "?" : trimmed[..1].ToUpperInvariant();
        }
    }

    /// <summary>
    /// Обновляет картинку, только если сменился отпечаток.
    /// </summary>
    /// <remarks>
    /// Объявления приходят каждые четыре секунды, и новый ImageSource на каждое означал бы,
    /// что CollectionView заново загружает картинку в каждой строке — это видно глазом
    /// как мигание, и тем сильнее, чем длиннее список.
    ///
    /// Фабрика, а не готовый поток: StreamImageSource зовёт её заново при каждой загрузке —
    /// при переиспользовании строки, при смене темы, при возврате из фона. Один поток
    /// к тому моменту уже закрыт, и картинка пропала бы при первой же прокрутке.
    /// </remarks>
    public void ApplyAvatar(AvatarImage? image)
    {
        if (image?.Tag == _avatarTag)
            return;

        _avatarTag = image?.Tag;
        Avatar = image is null ? null : ImageSource.FromStream(image.OpenRead);
    }

    public void Add(MessageViewModel message)
    {
        Messages.Add(message);

        while (Messages.Count > MaxMessages)
            Messages.RemoveAt(0);
    }

    /// <summary>
    /// Передачи, которые показывает заливка в списке: идущие и те, что дошли, пока шли они.
    /// Пустеет, когда не идёт ни одна.
    /// </summary>
    /// <remarks>
    /// Дошедшие остаются в сводке, иначе заливка пятилась бы. Несколько выбранных файлов
    /// уходят каждый своей передачей, и с одними лишь идущими первый из пяти одинаковых
    /// доводил бы её до пятой части строки, а закончившись, выпадал бы из суммы — и снова
    /// пусто. Сорвавшиеся — отклонённые, отменённые, неудавшиеся — выпадают сразу:
    /// их остаток уже не пройдёт, и заливка, ждущая его, никогда бы не дошла до конца.
    /// </remarks>
    private readonly List<TransferViewModel> _shown = [];

    /// <summary>
    /// Заводит строку передачи или обновляет её и пересчитывает сводку для списка.
    /// Возвращает строку — ей ещё пересчитывают скорость, пока передача идёт.
    /// </summary>
    /// <remarks>
    /// Доля считается по байтам, а не средним долей. Двадцать снимков рядом с видео
    /// на пару гигабайт показывали бы полдела, когда почти всё ещё впереди.
    ///
    /// Сводка складывается заново на каждый отчёт. Отчёты приходят не чаще десяти раз
    /// в секунду на передачу, а самих передач единицы, так что копить суммы
    /// по приращениям не за что.
    /// </remarks>
    public TransferViewModel ApplyTransfer(TransferProgress progress)
    {
        var transfer = Transfers.FirstOrDefault(t => t.TransferId == progress.TransferId);

        if (transfer is null)
        {
            transfer = TransferViewModel.From(progress);
            Transfers.Add(transfer);
        }
        else
        {
            transfer.Apply(progress);
        }

        if (!transfer.IsFinished && !_shown.Contains(transfer))
            _shown.Add(transfer);

        _shown.RemoveAll(t => t.IsFinished && t.State != TransferState.Completed);

        if (_shown.TrueForAll(t => t.IsFinished))
            _shown.Clear();

        long total = 0;
        long transferred = 0;

        foreach (var shown in _shown)
        {
            total += shown.TotalBytes;

            // Дошедшая — целиком. Объём в предложении предварительный, и пройденное
            // может с ним разойтись, а «дошла» значит «вся».
            transferred += shown.IsFinished ? shown.TotalBytes : shown.TransferredBytes;
        }

        IsTransferring = _shown.Count > 0;
        TransferFraction = total > 0 ? Math.Clamp((double)transferred / total, 0, 1) : 0;
        HasFinishedTransfers = Transfers.Any(t => t.IsFinished);

        return transfer;
    }

    /// <summary>
    /// Убирает строки законченных передач, а идущие оставляет.
    /// </summary>
    /// <remarks>
    /// Все законченные разом, а не по одной: несколько файлов уходят каждый своей
    /// передачей, и двадцать фотографий с телефона оставляли бы двадцать строк.
    ///
    /// Идущую убрать нельзя: вместе со строкой ушла бы и её «Отмена».
    ///
    /// Сводки для заливки в списке закрытие не касается. Дошедшие, пока идёт хоть одна,
    /// остаются в ней и после закрытия, иначе заливка отступила бы ровно по нажатию.
    /// Воскреснуть убранная строка не может: после окончательного отчёта о передаче
    /// движок о ней больше не сообщает.
    /// </remarks>
    public void CloseFinishedTransfers()
    {
        for (var i = Transfers.Count - 1; i >= 0; i--)
        {
            if (Transfers[i].IsFinished)
                Transfers.RemoveAt(i);
        }

        HasFinishedTransfers = false;
    }
}
