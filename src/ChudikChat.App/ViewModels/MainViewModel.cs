using System.Collections.ObjectModel;
using System.Net;
using ChudikChat.App.Services;
using ChudikChat.Core;
using ChudikChat.Core.Model;
using ChudikChat.Core.Transfer;
using CommunityToolkit.Maui.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChudikChat.App.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly ChatSession _session;
    private readonly Dictionary<PeerId, PeerViewModel> _byId = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    public partial PeerViewModel? SelectedPeer { get; set; }

    [ObservableProperty]
    public partial string Draft { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string MyName { get; set; } = string.Empty;

    /// <summary>Своя картинка учётной записи. null — в шапке её просто нет.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMyAvatar))]
    public partial ImageSource? MyAvatar { get; set; }

    [ObservableProperty]
    public partial string Status { get; set; } = "запускаюсь…";

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    /// <summary>
    /// Вопрос на плашке «Поделиться»: кому отправить. null — делиться нечем, плашки нет.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingShare))]
    public partial string? ShareQuestion { get; set; }

    /// <summary>То, чем поделились из другого приложения и что ждёт выбора собеседника.</summary>
    private IncomingShare? _pendingShare;

    /// <summary>
    /// Идущие передачи со всеми собеседниками: им раз в секунду пересчитывается скорость.
    /// </summary>
    /// <remarks>
    /// Таймер один на всех, а не свой у каждой передачи: двадцать фотографий с телефона —
    /// это двадцать передач разом, и их строки обновлялись бы вразнобой. Когда не идёт
    /// ни одна, таймер стоит: на телефоне будить приложение каждую секунду просто так —
    /// это батарея.
    /// </remarks>
    private readonly HashSet<TransferViewModel> _running = [];

    private IDispatcherTimer? _rateTimer;

    public MainViewModel(ChatSession session)
    {
        _session = session;

        Engine.PeerAppeared += peer => OnUi(() => ApplyPeer(peer));
        Engine.PeerUpdated += peer => OnUi(() => ApplyPeer(peer));
        Engine.PeerGone += id => OnUi(() => ApplyPeerGone(id));
        Engine.MessageReceived += message => OnUi(() => ApplyIncoming(message));
        Engine.TransferChanged += progress => OnUi(() => ApplyTransfer(progress));
        Engine.Diagnostic += text => OnUi(() => Status = text);

        Engine.TransferDecider = AskAboutTransferAsync;
    }

    public ChatEngine Engine => _session.Engine;

    public ObservableCollection<PeerViewModel> Peers { get; } = [];

    public bool HasSelection => SelectedPeer is not null;

    public bool HasMyAvatar => MyAvatar is not null;

    public bool CanSendFolders => PlatformEnvironment.CanSendFolders;

    public bool HasPendingShare => ShareQuestion is not null;

    public async Task InitializeAsync()
    {
        await _session.StartAsync();

        MyName = Engine.LocalDisplayName;
        ShowPort();

        // Намеренно без await: картинка не должна задерживать появление окна.
        // Соседи узнают о ней со следующего объявления, то есть через несколько секунд.
        _ = LoadMyAvatarAsync();
    }

    /// <summary>
    /// Порт в строке состояния: его вводят на другом устройстве в «Подключиться по адресу».
    /// </summary>
    public void ShowPort() => Status = $"слушаю порт {Engine.ListenPort}";

    /// <summary>
    /// Забирает картинку учётной записи и отдаёт её движку.
    /// </summary>
    /// <remarks>
    /// Годность решает ядро: оно же считает отпечаток, который поедет в сеть, и оно же
    /// проверяет чужие картинки — проверка должна быть одна на всех, иначе головы
    /// разойдутся в том, что считать картинкой.
    /// </remarks>
    private async Task LoadMyAvatarAsync()
    {
        try
        {
            var bytes = await _session.LocalAvatarAsync().ConfigureAwait(false);
            if (bytes is null || !Avatars.TryCreate(bytes, out var avatar))
                return;

            Engine.LocalAvatar = avatar;
            OnUi(() => MyAvatar = ImageSource.FromStream(avatar.OpenRead));
        }
        catch (Exception)
        {
            // Аватар — украшение. Ронять из-за него запуск не за что.
        }
    }

    // ─── События движка ──────────────────────────────────────────────────────

    /// <summary>Заводит или обновляет строку собеседника по его объявлению.</summary>
    /// <remarks>
    /// Собеседника отсюда не выбираем, даже единственного. В узкой раскладке —
    /// а на телефоне она всегда — выбор открывает переписку и прячет список,
    /// и Чудик, запущенный при соседях в сети, встречал бы человека чужим чатом
    /// вместо списка. С кем говорить, решает человек.
    /// </remarks>
    private void ApplyPeer(PeerSnapshot snapshot)
    {
        if (!_byId.ContainsKey(snapshot.Id))
            Reclaim(snapshot);

        var peer = GetOrCreate(snapshot.Id);

        peer.DisplayName = snapshot.DisplayName;
        peer.Address = snapshot.PrimaryEndpoint?.ToString() ?? string.Empty;
        peer.IsOnline = true;
        peer.Platform = snapshot.Platform;
        peer.ApplyAvatar(snapshot.Avatar);
    }

    /// <summary>
    /// Отдаёт вернувшемуся собеседнику его прежнюю погасшую строку.
    /// </summary>
    /// <remarks>
    /// Идентификатор пира — GUID процесса, поэтому собеседник, закрывший Чудика
    /// и открывший снова, приходит незнакомцем. Без этого в списке оказались бы
    /// две строки с одним именем: серая с перепиской и живая пустая — ровно та
    /// путаница, ради устранения которой список и научился различать присутствие.
    ///
    /// Живые строки не склеиваются никогда, и это не осторожность, а условие
    /// работы: два экземпляра на одной машине — два законных пира, на чём держится
    /// весь цикл отладки. Склеиться можно только с тем, кто уже ушёл.
    ///
    /// Безымянные не склеиваются тоже. Имени у них нет, и все они зовутся
    /// одинаково — «Без имени»; по такому совпадению два разных телефона сошлись
    /// бы в одного собеседника вместе с чужой перепиской.
    ///
    /// Совпадение по имени — это доверие имени, а его объявляет о себе сам пир.
    /// Сосед, назвавшийся как ваш собеседник, займёт его строку. В сети без
    /// шифрования он в любом случае появился бы в списке под этим именем;
    /// разница лишь в том, что к строке прилагается прочитанное раньше.
    /// </remarks>
    private void Reclaim(PeerSnapshot snapshot)
    {
        if (snapshot.DisplayName == DeviceNames.Fallback)
            return;

        foreach (var candidate in Peers)
        {
            if (candidate.IsOnline || candidate.Platform != snapshot.Platform)
                continue;

            if (!string.Equals(candidate.DisplayName, snapshot.DisplayName, StringComparison.Ordinal))
                continue;

            _byId.Remove(candidate.Id);
            candidate.Id = snapshot.Id;
            _byId[snapshot.Id] = candidate;
            return;
        }
    }

    /// <summary>
    /// Ушедшего собеседника не выбрасываем, если с ним есть переписка: строка,
    /// исчезающая из-под курсора посреди чтения, раздражает сильнее, чем лишняя строка.
    /// </summary>
    /// <remarks>
    /// Прощание пира, успевшего вернуться, сюда доходит уже безвредным: строку
    /// забрал новый идентификатор, и по старому ключу таблица ничего не находит.
    /// </remarks>
    private void ApplyPeerGone(PeerId id)
    {
        if (!_byId.TryGetValue(id, out var peer))
            return;

        // Признак гасим до всякого ветвления, в том числе у строки, которую сейчас
        // выбросим. Из списка она уходит, но объект живёт: ссылку на него держит
        // открытый диалог выбора файлов и начатое перетаскивание, и решают они
        // по этому самому признаку. Оставь мы его гореть — файл ушёл бы пиру,
        // которого движок уже забыл, а отчёт о передаче завёл бы в списке новую
        // строку, зелёную навсегда: гасить её больше нечему, прощание уже прошло.
        peer.IsOnline = false;

        if (peer.Messages.Count > 0 || peer.Transfers.Count > 0)
            return;

        _byId.Remove(id);
        Peers.Remove(peer);

        if (SelectedPeer == peer)
            SelectedPeer = null;
    }

    private void ApplyIncoming(ChatMessage message)
    {
        var peer = GetOrCreate(message.Peer);
        peer.Add(MessageViewModel.From(message));

        if (SelectedPeer != peer)
            peer.UnreadCount++;

        // Сюда попадают только входящие: свои сообщения добавляются в SendAsync.
        NotificationSound.Play();
    }

    private void ApplyTransfer(TransferProgress progress)
    {
        var peer = FindByTransfer(progress.TransferId) ?? GetOrCreate(progress.Peer);
        var transfer = peer.ApplyTransfer(progress);

        if (transfer.State == TransferState.Running)
            WatchRate(transfer);
        else if (_running.Remove(transfer) && _running.Count == 0)
            _rateTimer?.Stop();

        ScreenAwake.Follow(transfer);
    }

    /// <summary>
    /// Собеседник, в переписке которого стоит эта незаконченная передача. null — её ещё нигде нет.
    /// </summary>
    /// <remarks>
    /// Искать собеседника по идентификатору из отчёта мало. Движок до конца передачи называет
    /// того, с кем она началась, а строка за это время могла перейти к новому идентификатору —
    /// см. <see cref="Reclaim"/>. По старому таблица уже ничего не находит, и ответ на такое
    /// предложение заводил вторую строку, «Без имени» и зелёную навсегда, а передача
    /// в переписке так и ждала решения.
    ///
    /// Законченные не в счёт. Номер входящей передачи придумывает отправитель, и под номером
    /// уже прошедшей чужое встало бы не в свою переписку. Среди незаконченных одинаковых
    /// номеров не бывает — за этим следит движок.
    /// </remarks>
    private PeerViewModel? FindByTransfer(Guid transferId) =>
        Peers.FirstOrDefault(peer => peer.Transfers.Any(t => t.TransferId == transferId && !t.IsFinished));

    private void WatchRate(TransferViewModel transfer)
    {
        if (!_running.Add(transfer))
            return;

        if (_rateTimer is null)
        {
            // Таймер диспетчера: тик приходит в поток UI, где строкам и место.
            _rateTimer = Application.Current?.Dispatcher.CreateTimer();
            if (_rateTimer is null)
                return;

            _rateTimer.Interval = TimeSpan.FromSeconds(1);
            _rateTimer.Tick += (_, _) => RefreshRates();
        }

        if (!_rateTimer.IsRunning)
            _rateTimer.Start();
    }

    private void RefreshRates()
    {
        foreach (var transfer in _running)
            transfer.RefreshRate();
    }

    private PeerViewModel GetOrCreate(PeerId id)
    {
        if (_byId.TryGetValue(id, out var existing))
            return existing;

        var peer = new PeerViewModel { Id = id };
        _byId[id] = peer;
        Peers.Add(peer);
        return peer;
    }

    /// <summary>
    /// Спрашивает пользователя про входящую передачу. Молча складывать чужие файлы
    /// на диск приложение не должно, поэтому по умолчанию — отказ.
    /// </summary>
    private async Task<TransferDecision> AskAboutTransferAsync(IncomingTransferOffer offer, CancellationToken ct)
    {
        var what = offer.IsDirectory
            ? $"папку «{offer.RootName}» ({offer.FileCount} файл(ов), {Size(offer.TotalBytes)})"
            : $"файл «{offer.RootName}» ({Size(offer.TotalBytes)})";

        // Предложение звучит, как входящее сообщение. Без звука оно, пришедшее в окно,
        // спрятанное в трей или ушедшее в фон, оставалось незамеченным: отправитель
        // ждал пять минут и получал «не ответил на предложение». Решение движок
        // спрашивает из своего потока, а звук живёт в потоке UI, как и в ApplyIncoming.
        OnUi(NotificationSound.Play);

        var accepted = await ConfirmAsync(
            "Входящая передача",
            $"{offer.PeerName} предлагает {what}.\n\nСохранить в {PlatformEnvironment.DescribeRoot(Engine.DownloadRoot)}?",
            "Принять",
            "Отклонить").ConfigureAwait(false);

        if (!accepted)
            return TransferDecision.Decline("получатель отказался");

        // Без ожидания: отправителю нужен ответ, а не то, что у нас на экране.
        OnUi(() => _ = OpenChatAsync(offer.TransferId));

        var root = await PlatformEnvironment.EnsureWritableAsync(Engine.DownloadRoot).ConfigureAwait(false);
        return TransferDecision.Accept(root);
    }

    /// <summary>
    /// Открывает переписку с тем, чью передачу приняли: её ход, «Отмена» и «Открыть» — там.
    /// </summary>
    /// <remarks>
    /// Пока «Поделиться» ждёт, кому отправить, переписка не открывается. Выбор собеседника
    /// в это время и есть ответ — см. <see cref="DeliverShare"/>, — и то, чем поделились,
    /// ушло бы тому, от кого всего лишь приняли файл. Приём тогда видно по заливке в списке.
    ///
    /// Строку ищем, а не заводим: она появилась вместе с предложением. Ищем по передаче:
    /// собеседник мог успеть перезапустить Чудика. Принимать тогда уже нечего, но почему,
    /// написано в той же переписке.
    ///
    /// Ищем до ожидания. Пока снимаются страницы, передача может и закончиться,
    /// а законченную <see cref="FindByTransfer"/> не видит.
    /// </remarks>
    private async Task OpenChatAsync(Guid transferId)
    {
        var peer = FindByTransfer(transferId);

        await AppShell.ShowMainPageAsync();

        if (_pendingShare is null && peer is not null)
            SelectedPeer = peer;
    }

    // ─── Команды ─────────────────────────────────────────────────────────────

    [RelayCommand]
    private async Task SendAsync()
    {
        var peer = SelectedPeer;

        // Поле WinUI хранит перевод строки одиночным \r, а Android переносит
        // строку по \n. Приводим к \n, чтобы многострочное сообщение с Windows
        // и на телефоне пришло в несколько строк.
        var text = Draft.Trim().ReplaceLineEndings("\n");

        if (peer is null || !peer.IsOnline || text.Length == 0)
            return;

        Draft = string.Empty;

        var pending = new MessageViewModel
        {
            Id = Guid.NewGuid(),
            Text = text,
            At = DateTimeOffset.Now,
            IsMine = true,
            State = MessageState.Sending,
        };

        peer.Add(pending);

        var result = await Engine.SendTextAsync(peer.Id, text).ConfigureAwait(false);
        OnUi(() => pending.State = result.State);
    }

    [RelayCommand]
    private async Task PickFilesAsync()
    {
        var peer = SelectedPeer;
        if (peer is null || !peer.IsOnline)
            return;

#if IOS
        await PickOnPhoneAsync(peer);
#else
        IEnumerable<FileResult>? picked;
        try
        {
            picked = await FilePicker.Default.PickMultipleAsync();
        }
        catch (Exception e)
        {
            Status = $"выбор файлов не удался: {e.Message}";
            return;
        }

        if (picked is null)
            return;

        foreach (var file in picked)
            _ = SendPathAsync(peer, file.FullPath, isFolder: false);
#endif
    }

#if IOS
    /// <summary>
    /// То же на iPhone. Выбранное там — не пути на диске, а готовые источники, как в «Поделиться»
    /// на Android, и уходит оно той же дорогой.
    /// </summary>
    private async Task PickOnPhoneAsync(PeerViewModel peer)
    {
        try
        {
            foreach (var source in await Platforms.iOS.PhonePicker.PickAsync())
                _ = SendSharedAsync(peer, source);
        }
        catch (Exception e)
        {
            Status = $"выбор файлов не удался: {e.Message}";
        }
    }
#endif

    [RelayCommand]
    private async Task PickFolderAsync()
    {
        var peer = SelectedPeer;
        if (peer is null || !peer.IsOnline || !CanSendFolders)
            return;

        try
        {
            var result = await FolderPicker.Default.PickAsync(CancellationToken.None);
            if (!result.IsSuccessful || result.Folder is null)
                return;

            _ = SendPathAsync(peer, result.Folder.Path, isFolder: true);
        }
        catch (Exception e)
        {
            Status = $"выбор папки не удался: {e.Message}";
        }
    }

    /// <summary>Отправка файла или папки по готовому пути — сюда же приходит перетаскивание.</summary>
    /// <remarks>
    /// Проверка на присутствие стоит именно здесь, хотя зовущие её команды проверяют
    /// то же самое сами. Сюда приходит перетаскивание из окна, минуя разметку и
    /// команды вовсе, и без этой строки файл, бро́шенный на погасшего собеседника,
    /// уходил бы в никуда молча.
    /// </remarks>
    public async Task SendPathAsync(PeerViewModel peer, string path, bool isFolder)
    {
        if (IsGone(peer))
            return;

        try
        {
            if (isFolder || Directory.Exists(path))
                await Engine.SendFolderAsync(peer.Id, path).ConfigureAwait(false);
            else
                await Engine.SendFileAsync(peer.Id, path).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            OnUi(() => Status = $"не удалось отправить {Path.GetFileName(path)}: {e.Message}");
        }
    }

    /// <summary>Собеседник ушёл, и отправлять некому. Говорит об этом сам.</summary>
    private bool IsGone(PeerViewModel peer)
    {
        if (peer.IsOnline)
            return false;

        OnUi(() => Status = $"{peer.DisplayName} не в сети — отправить нечем");
        return true;
    }

    /// <summary>
    /// Принимает то, чем поделились из другого приложения, и ждёт выбора собеседника.
    /// </summary>
    /// <remarks>
    /// Не отправляет сразу никому, даже единственному собеседнику в сети: кому — решает
    /// человек, ровно как при запуске Чудика. Выбор собеседника открывает переписку с ним
    /// и отправляет туда — см. <see cref="DeliverShare"/>.
    ///
    /// Выбор снимается, и не только ради узкой раскладки, где иначе за открытой перепиской
    /// не видно списка. Нажатие на уже выбранного собеседника выбора не меняет, и тому,
    /// с кем переписка была открыта, отправить было бы нечем.
    ///
    /// Новое «Поделиться» вытесняет прежнее, ещё не отправленное: человек передумал.
    /// Закрывать у вытесненного нечего — файл открывается только при отправке.
    /// </remarks>
    public void AcceptShare(IncomingShare share)
    {
        _pendingShare = share;

        ShareQuestion = share.Files.Count switch
        {
            0 => "Кому отправить текст?",
            1 => $"Кому отправить «{share.Files[0].RootName}»?",
            var count => $"Кому отправить {count} {FilesWord(count)}?",
        };

        SelectedPeer = null;
    }

    [RelayCommand]
    private void CancelShare()
    {
        _pendingShare = null;
        ShareQuestion = null;
    }

    /// <summary>
    /// Отправляет то, чем поделились, выбранному собеседнику.
    /// </summary>
    /// <remarks>
    /// Переписку с выбранным открывает сам выбор, как и без всякого «Поделиться»:
    /// страница перекладывает раскладку по смене <see cref="SelectedPeer"/>. Здесь только
    /// доставка, а строки её передач человек видит уже в открывшейся переписке.
    ///
    /// Ушедшему не отправляем, и плашка остаётся: доставить некому. Переписка с ним
    /// открывается всё равно — по ней и видно, что он не в сети, — а другого собеседника
    /// можно выбрать, вернувшись к списку. Файлы уходят как выбранные кнопкой «Файл» —
    /// каждый своей передачей и все разом. Текст — в поле ввода, а не в сеть: поделиться ссылкой
    /// и отправить её — не одно и то же, и перед отправкой её захочется дописать.
    /// Набранное раньше не затирается — текст встаёт следующей строкой.
    /// </remarks>
    private void DeliverShare(PeerViewModel peer)
    {
        if (_pendingShare is not { } share || !peer.IsOnline)
            return;

        CancelShare();

        foreach (var file in share.Files)
            _ = SendSharedAsync(peer, file);

        if (share.Text is { } text)
            Draft = Draft.Length == 0 ? text : $"{Draft}\n{text}";
    }

    private async Task SendSharedAsync(PeerViewModel peer, ITransferSource source)
    {
        // Пока на iPhone выбирали снимки, собеседник мог уйти.
        if (IsGone(peer))
            return;

        try
        {
            await Engine.SendAsync(peer.Id, source).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            OnUi(() => Status = $"не удалось отправить {source.RootName}: {e.Message}");
        }
        finally
        {
            // Файл из «Поделиться» держится открытым от предложения до отправки,
            // и отказ собеседника его иначе так и не закрыл бы.
            (source as IDisposable)?.Dispose();
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        IsBusy = true;
        try
        {
            await Engine.RefreshPeersAsync().ConfigureAwait(false);
            OnUi(() => Status = "спросил, кто в сети");
        }
        finally
        {
            OnUi(() => IsBusy = false);
        }
    }

    /// <summary>Запасной путь, когда в сети зарезан multicast.</summary>
    [RelayCommand]
    private async Task AddByAddressAsync()
    {
        var answer = await PromptAsync(
            "Подключиться по адресу",
            "Адрес и порт устройства, например 192.168.1.42:51000",
            string.Empty);

        if (string.IsNullOrWhiteSpace(answer))
            return;

        if (!IPEndPoint.TryParse(answer.Trim(), out var endpoint))
        {
            Status = $"не разбирается как адрес: {answer}";
            return;
        }

        var sent = await Engine.SendTextToAsync(endpoint, "Привет!").ConfigureAwait(false);

        OnUi(() =>
        {
            if (sent.State != MessageState.Delivered)
            {
                Status = $"{endpoint} не отвечает";
                return;
            }

            var peer = GetOrCreate(sent.Peer);
            peer.Add(MessageViewModel.From(sent));
            SelectedPeer = peer;
            Status = $"подключился к {endpoint}";
        });
    }

    [RelayCommand]
    private async Task RenameAsync()
    {
        var answer = await PromptAsync("Как меня видят", "Имя в списке участников", MyName);
        if (string.IsNullOrWhiteSpace(answer))
            return;

        Engine.LocalDisplayName = answer.Trim();
        MyName = Engine.LocalDisplayName;
        PlatformEnvironment.RememberName(MyName);
    }

    [RelayCommand]
    private void CancelTransfer(TransferViewModel? transfer)
    {
        if (transfer is not null)
            Engine.CancelTransfer(transfer.TransferId);
    }

    /// <summary>«Закрыть» над строками передач: убирает законченные у открытого собеседника.</summary>
    /// <remarks>
    /// Принятые файлы остаются где лежали: убирается строка, а не то, что пришло.
    /// </remarks>
    [RelayCommand]
    private void CloseTransfers() => SelectedPeer?.CloseFinishedTransfers();

    [RelayCommand]
    private async Task OpenFolderAsync(TransferViewModel? transfer)
    {
        if (transfer?.DestinationPath is not { } path)
            return;

        try
        {
            await ReceivedLauncher.OpenAsync(path);
        }
        catch (Exception e)
        {
            Status = $"не удалось открыть принятое: {e.Message}";
        }
    }

    /// <summary>
    /// Кладёт текст сообщения в буфер обмена целиком.
    /// </summary>
    /// <remarks>
    /// Перевода в главный поток здесь нет намеренно. Буфер обмена у всех трёх систем —
    /// главный поток и передний план: WinRT бросает RPC_E_WRONG_THREAD из чужого потока
    /// и отказывает свёрнутому окну, UIKit и Android ведут себя недетерминированно.
    /// Команда всегда приходит из нажатия, то есть уже оттуда, откуда надо. Звать её
    /// из фоновых задач нельзя.
    ///
    /// Android 13 и новее показывает своё «Скопировано» сам, и строка состояния его
    /// дублирует. Убирать её из-за этого не за что: на Windows и macOS система не
    /// показывает ничего, а без отклика непонятно, сработало ли.
    ///
    /// На iPhone система тоже молчит, а строки состояния при открытой переписке не видно:
    /// раскладка там всегда узкая. Поэтому там своё всплывающее «Скопировано».
    /// </remarks>
    [RelayCommand]
    private async Task CopyTextAsync(MessageViewModel? message)
    {
        if (message is null)
            return;

        try
        {
            await Clipboard.Default.SetTextAsync(message.Text);
            Status = "скопировал в буфер обмена";
#if IOS
            await CommunityToolkit.Maui.Alerts.Toast.Make("Скопировано").Show();
#endif
        }
        catch (Exception e)
        {
            Status = $"не удалось скопировать: {e.Message}";
        }
    }

    [RelayCommand]
    private void GoBack() => SelectedPeer = null;

    /// <summary>
    /// Открывает экран «О программе».
    /// </summary>
    /// <remarks>
    /// Навигация здесь, а не в коде страницы, по той же причине, по которой здесь
    /// же живут диалоги: все кнопки шапки привязаны командами, и одна кнопка
    /// с обработчиком выбивалась бы из ряда. Возврат никто не пишет — его даёт
    /// стек навигации Shell, и на Android это аппаратная «Назад».
    /// </remarks>
    [RelayCommand]
    private static Task ShowAboutAsync() => Shell.Current.GoToAsync("about");

    /// <remarks>
    /// Подписи времени пересчитываются здесь, при открытии переписки, а не по таймеру.
    /// Переписка, открытая через полночь, покажет вчерашнее без даты, пока её
    /// не откроют заново.
    /// </remarks>
    partial void OnSelectedPeerChanged(PeerViewModel? value)
    {
        if (value is null)
            return;

        value.UnreadCount = 0;

        foreach (var message in value.Messages)
            message.RefreshTimeText();

        DeliverShare(value);
    }

    // ─── Мелочи ──────────────────────────────────────────────────────────────

    /// <summary>
    /// События движка приходят из его потока. WinUI бросает COMException на обновление
    /// CollectionView из чужого потока, Android даёт недетерминированные падения.
    /// </summary>
    private static void OnUi(Action action)
    {
        if (MainThread.IsMainThread)
            action();
        else
            MainThread.BeginInvokeOnMainThread(action);
    }

    private static Task<bool> ConfirmAsync(string title, string message, string accept, string cancel) =>
        MainThread.InvokeOnMainThreadAsync(() => Shell.Current.DisplayAlertAsync(title, message, accept, cancel));

    private static Task<string?> PromptAsync(string title, string message, string initial) =>
        MainThread.InvokeOnMainThreadAsync(() =>
            Shell.Current.DisplayPromptAsync(title, message, "Готово", "Отмена", initialValue: initial));

    private static string FilesWord(int count) => (count % 10, count % 100) switch
    {
        (_, >= 11 and <= 14) => "файлов",
        (1, _) => "файл",
        (>= 2 and <= 4, _) => "файла",
        _ => "файлов",
    };

    public static string Size(long value) => value switch
    {
        >= 1L << 30 => $"{value / (double)(1L << 30):0.#} ГБ",
        >= 1L << 20 => $"{value / (double)(1L << 20):0.#} МБ",
        >= 1L << 10 => $"{value / (double)(1L << 10):0.#} КБ",
        _ => $"{value} Б",
    };
}
