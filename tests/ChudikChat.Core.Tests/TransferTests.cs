using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using ChudikChat.Core;
using ChudikChat.Core.Model;
using ChudikChat.Core.Transfer;
using ChudikChat.Core.Wire;

namespace ChudikChat.Core.Tests;

public sealed class TransferTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly string _sandbox = Path.Combine(
        Path.GetTempPath(),
        "chudik-tests",
        Guid.NewGuid().ToString("N")[..8]);

    public TransferTests() => Directory.CreateDirectory(_sandbox);

    private string Downloads => Path.Combine(_sandbox, "принято");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_sandbox))
                Directory.Delete(_sandbox, recursive: true);
        }
        catch (IOException)
        {
            // Временная папка переживёт.
        }
    }

    [Fact]
    public async Task Single_file_arrives_byte_for_byte()
    {
        var source = Path.Combine(_sandbox, "исходный.bin");
        var content = RandomNumberGenerator.GetBytes(3 * 1024 * 1024);
        await File.WriteAllBytesAsync(source, content, TestToken);

        var (progress, received) = await SendAsync(source, engine => engine.SendFileAsync);

        Assert.Equal(TransferState.Completed, progress.State);
        Assert.Equal(Path.Combine(Downloads, "Алиса", "исходный.bin"), received);
        Assert.Equal(content, await File.ReadAllBytesAsync(received, TestToken));

        // Ни промежуточной папки, ни папки на передачу — только сам файл.
        Assert.Equal([received], Directory.GetFileSystemEntries(Path.Combine(Downloads, "Алиса")));
    }

    [Fact]
    public async Task Files_from_one_peer_share_one_folder_and_never_overwrite()
    {
        var first = Path.Combine(_sandbox, "первый", "фото.jpg");
        var second = Path.Combine(_sandbox, "второй", "фото.jpg");
        var other = Path.Combine(_sandbox, "второй", "видео.mp4");

        var contents = new Dictionary<string, byte[]>();
        foreach (var path in new[] { first, second, other })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            contents[path] = RandomNumberGenerator.GetBytes(64 * 1024);
            await File.WriteAllBytesAsync(path, contents[path], TestToken);
        }

        Directory.CreateDirectory(Downloads);

        await using var alice = new ChatEngine { LocalDisplayName = "Алиса" };
        await using var bob = new ChatEngine { LocalDisplayName = "Боб" };

        bob.TransferDecider = (_, _) => Task.FromResult(TransferDecision.Accept(Downloads));

        await StartAndIntroduceAsync(alice, bob);

        // Как с телефона: каждый файл — отдельная передача, и все разом.
        var sent = await Task.WhenAll(
            alice.SendFileAsync(bob.LocalId, first, TestToken),
            alice.SendFileAsync(bob.LocalId, second, TestToken),
            alice.SendFileAsync(bob.LocalId, other, TestToken));

        Assert.All(sent, p => Assert.Equal(TransferState.Completed, p.State));

        var folder = Path.Combine(Downloads, "Алиса");
        Assert.Equal([folder], Directory.GetDirectories(Downloads));
        Assert.Empty(Directory.GetDirectories(folder));

        var names = Directory.GetFiles(folder).Select(path => Path.GetFileName(path)).Order().ToArray();
        Assert.Equal(["видео.mp4", "фото (1).jpg", "фото.jpg"], names);

        // Какое из двух «фото» пришло первым, решает гонка, но оба целы и не перемешаны.
        var photos = new[] { "фото.jpg", "фото (1).jpg" }
            .Select(name => File.ReadAllBytes(Path.Combine(folder, name)))
            .ToArray();

        Assert.Contains(photos, bytes => bytes.SequenceEqual(contents[first]));
        Assert.Contains(photos, bytes => bytes.SequenceEqual(contents[second]));
        Assert.Equal(contents[other], await File.ReadAllBytesAsync(Path.Combine(folder, "видео.mp4"), TestToken));
    }

    [Fact]
    public async Task Awkward_tree_survives_the_round_trip()
    {
        var root = Path.Combine(_sandbox, "дерево");
        var expected = BuildAwkwardTree(root);

        var (progress, received) = await SendAsync(root, engine => engine.SendFolderAsync);

        Assert.Equal(TransferState.Completed, progress.State);
        Assert.Equal(Path.Combine(Downloads, "Алиса", "дерево"), received);
        Assert.True(Directory.Exists(received));

        foreach (var (relative, bytes) in expected)
        {
            var path = Path.Combine(received, relative.Replace('/', Path.DirectorySeparatorChar));

            if (bytes is null)
            {
                Assert.True(Directory.Exists(path), $"пустая папка не доехала: {relative}");
                continue;
            }

            Assert.True(File.Exists(path), $"файл не доехал: {relative}");
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path, TestToken));
        }

        // Ничего лишнего: .part-файлов после успешной передачи остаться не должно.
        Assert.Empty(Directory.GetFiles(received, "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Declined_transfer_leaves_nothing_behind()
    {
        var source = Path.Combine(_sandbox, "ненужный.bin");
        await File.WriteAllBytesAsync(source, RandomNumberGenerator.GetBytes(1024), TestToken);

        Directory.CreateDirectory(Downloads);

        await using var alice = new ChatEngine { LocalDisplayName = "Алиса" };
        await using var bob = new ChatEngine { LocalDisplayName = "Боб" };

        bob.TransferDecider = (_, _) => Task.FromResult(TransferDecision.Decline("не сегодня"));

        await StartAndIntroduceAsync(alice, bob);

        var progress = await alice.SendFileAsync(bob.LocalId, source, TestToken);

        Assert.Equal(TransferState.Declined, progress.State);
        Assert.Contains("не сегодня", progress.Error);
        Assert.Empty(Directory.GetDirectories(Downloads));
    }

    [Fact]
    public async Task Cancelled_transfer_leaves_no_partial_files()
    {
        Directory.CreateDirectory(Downloads);

        await using var alice = new ChatEngine { LocalDisplayName = "Алиса" };
        await using var bob = new ChatEngine { LocalDisplayName = "Боб" };

        bob.TransferDecider = (_, _) => Task.FromResult(TransferDecision.Accept(Downloads));

        var running = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        alice.TransferChanged += p =>
        {
            if (p.State == TransferState.Running && p.TransferredBytes > 0)
                running.TrySetResult(p.TransferId);
        };

        await StartAndIntroduceAsync(alice, bob);

        // Источник отдаёт байты медленно, чтобы отмена пришлась на середину, а не на конец.
        var source = new ThrottledSource("медленный.bin", 16 * 1024 * 1024, TimeSpan.FromMilliseconds(40));
        var send = alice.SendAsync(bob.LocalId, source, TestToken);

        var transferId = await running.Task.WaitAsync(Patience);
        Assert.True(alice.CancelTransfer(transferId), "передача должна быть известна движку");

        var progress = await send.WaitAsync(Patience);
        Assert.Equal(TransferState.Cancelled, progress.State);

        // Получателю нужен миг, чтобы заметить обрыв и снести промежуточную папку.
        // Папка собеседника остаётся — пустой.
        await WaitUntilAsync(
            () => Directory.GetFileSystemEntries(Path.Combine(Downloads, "Алиса")).Length == 0,
            "промежуточная папка должна быть удалена целиком");
    }

    [Fact]
    public async Task Receiver_cancel_reaches_the_sender_and_is_not_resent()
    {
        Directory.CreateDirectory(Downloads);

        await using var alice = new ChatEngine { LocalDisplayName = "Алиса" };
        await using var bob = new ChatEngine { LocalDisplayName = "Боб" };

        var asked = 0;
        bob.TransferDecider = (_, _) =>
        {
            Interlocked.Increment(ref asked);
            return Task.FromResult(TransferDecision.Accept(Downloads));
        };

        var running = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        bob.TransferChanged += p =>
        {
            if (p.State == TransferState.Running && p.TransferredBytes > 0)
                running.TrySetResult(p.TransferId);
        };

        await StartAndIntroduceAsync(alice, bob);

        // Второй адрес того же Боба. С ним прежний код, получив сброс, начинал передачу
        // заново, и Боб видел «Принять?» второй раз — сразу после своей же «Отмены».
        // На macOS 127.0.0.2 не заведён: второго адреса там не будет, и проверится одна причина.
        await alice.SendTextToAsync(
            new IPEndPoint(IPAddress.Parse("127.0.0.2"), bob.ListenPort),
            "второй адрес",
            TestToken);

        var source = new ThrottledSource("медленный.bin", 16 * 1024 * 1024, TimeSpan.FromMilliseconds(40));
        var send = alice.SendAsync(bob.LocalId, source, TestToken);

        var transferId = await running.Task.WaitAsync(Patience);
        Assert.True(bob.CancelTransfer(transferId), "передача должна быть известна получателю");

        var progress = await send.WaitAsync(Patience);

        Assert.Equal(TransferState.Failed, progress.State);
        Assert.Contains("приём отменён", progress.Error);
        Assert.Equal(1, Volatile.Read(ref asked));
    }

    [Fact]
    public async Task Receiver_failure_reason_reaches_the_sender()
    {
        Directory.CreateDirectory(Downloads);

        await using var alice = new ChatEngine { LocalDisplayName = "Алиса" };
        await using var bob = new ChatEngine { LocalDisplayName = "Боб" };

        bob.TransferDecider = (_, _) => Task.FromResult(TransferDecision.Accept(Downloads));

        var failed = new TaskCompletionSource<TransferProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        bob.TransferChanged += p =>
        {
            if (p.State == TransferState.Failed)
                failed.TrySetResult(p);
        };

        await StartAndIntroduceAsync(alice, bob);

        // Файл подрос между предложением и отправкой: в сводке 8 МБ, а поедет 64. Получатель
        // отвергает запись, едва прочтя её заголовок, — отправитель в этот момент только
        // начал лить данные, и прежде причину у него съедал сброс соединения.
        var source = new GrowingSource("растущий.bin", declared: 8 * 1024 * 1024, actual: 64 * 1024 * 1024);
        var progress = await alice.SendAsync(bob.LocalId, source, TestToken);
        var refused = await failed.Task.WaitAsync(Patience);

        Assert.Equal(TransferState.Failed, progress.State);
        Assert.Contains("байтов больше обещанных", refused.Error);
        Assert.Contains(refused.Error!, progress.Error);
    }

    [Fact]
    public async Task Receiver_closing_the_app_reaches_the_sender()
    {
        Directory.CreateDirectory(Downloads);

        await using var alice = new ChatEngine { LocalDisplayName = "Алиса" };

        // Без await using: Боба закрываем посреди передачи сами, а второго закрытия
        // движок не переносит.
        var bob = new ChatEngine { LocalDisplayName = "Боб" };
        var bobClosed = false;

        try
        {
            bob.TransferDecider = (_, _) => Task.FromResult(TransferDecision.Accept(Downloads));

            var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bob.TransferChanged += p =>
            {
                if (p.State == TransferState.Running && p.TransferredBytes > 0)
                    running.TrySetResult();
            };

            await StartAndIntroduceAsync(alice, bob);

            var source = new ThrottledSource("медленный.bin", 16 * 1024 * 1024, TimeSpan.FromMilliseconds(40));
            var send = alice.SendAsync(bob.LocalId, source, TestToken);

            await running.Task.WaitAsync(Patience);
            await bob.DisposeAsync();
            bobClosed = true;

            var progress = await send.WaitAsync(Patience);

            Assert.Equal(TransferState.Failed, progress.State);
            Assert.Contains("Чудик закрыт", progress.Error);
        }
        finally
        {
            if (!bobClosed)
                await bob.DisposeAsync();
        }
    }

    /// <summary>
    /// iPhone свернули посреди передачи. Обе стороны узнают почему, и ни та ни другая
    /// не видит «отменено»: никто ничего не отменял.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Leaving_the_screen_breaks_a_transfer_and_says_why(bool senderLeaves)
    {
        Directory.CreateDirectory(Downloads);

        await using var alice = new ChatEngine { LocalDisplayName = "Алиса" };
        await using var bob = new ChatEngine { LocalDisplayName = "Боб" };

        bob.TransferDecider = (_, _) => Task.FromResult(TransferDecision.Accept(Downloads));

        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = new TaskCompletionSource<TransferProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        bob.TransferChanged += p =>
        {
            if (p.State == TransferState.Running && p.TransferredBytes > 0)
                running.TrySetResult();
            else if (p.State is not (TransferState.Offered or TransferState.Running))
                received.TrySetResult(p);
        };

        await StartAndIntroduceAsync(alice, bob);

        var source = new ThrottledSource("медленный.bin", 16 * 1024 * 1024, TimeSpan.FromMilliseconds(40));
        var send = alice.SendAsync(bob.LocalId, source, TestToken);
        await running.Task.WaitAsync(Patience);

        await (senderLeaves ? alice : bob).SuspendAsync().WaitAsync(Patience);

        var sent = await send.WaitAsync(Patience);
        var got = await received.Task.WaitAsync(Patience);

        Assert.Equal(TransferState.Failed, sent.State);
        Assert.Equal(TransferState.Failed, got.State);

        // Свернувшийся знает причину сам. Отправителю её присылает получатель,
        // а получателю об уходе отправителя говорит закрытое соединение.
        Assert.Contains("Чудик свёрнут", sent.Error);
        if (!senderLeaves)
            Assert.Equal("Чудик свёрнут", got.Error);

        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(Downloads, "Алиса")));
    }

    /// <summary>
    /// Свернули с вопросом «Принять?» на экране, вернулись и приняли. Предложение за это время
    /// не пропадает: отправитель всё ещё ждёт.
    /// </summary>
    [Fact]
    public async Task An_unanswered_offer_survives_leaving_the_screen()
    {
        Directory.CreateDirectory(Downloads);

        await using var alice = new ChatEngine { LocalDisplayName = "Алиса" };
        await using var phone = new ChatEngine { LocalDisplayName = "Телефон" };

        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<TransferDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        phone.TransferDecider = (_, _) =>
        {
            asked.TrySetResult();
            return answer.Task;
        };

        await StartAndIntroduceAsync(alice, phone);

        var source = Path.Combine(_sandbox, "фото.jpg");
        var content = RandomNumberGenerator.GetBytes(64 * 1024);
        await File.WriteAllBytesAsync(source, content, TestToken);

        var send = alice.SendFileAsync(phone.LocalId, source, TestToken);
        await asked.Task.WaitAsync(Patience);

        await phone.SuspendAsync().WaitAsync(Patience);
        await phone.ResumeAsync().WaitAsync(Patience);
        answer.SetResult(TransferDecision.Accept(Downloads));

        Assert.Equal(TransferState.Completed, (await send.WaitAsync(Patience)).State);
        Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(Downloads, "Алиса", "фото.jpg"), TestToken));
    }

    /// <summary>Как пропал отправитель, чьё предложение ждало решения.</summary>
    public enum Departure
    {
        /// <summary>Процесс убит: соединение сброшено ещё до ответа.</summary>
        Crashed,

        /// <summary>Отменил или устал ждать: соединение закрыто штатно, тоже до ответа.</summary>
        Left,

        /// <summary>Пропал из сети: соединение выглядит целым, сброс приходит уже на сам ответ.</summary>
        Unreachable,

        /// <summary>Ответа дождался, но начать не смог: скажем, файл за это время удалили.</summary>
        GaveUpAfterAnswer,
    }

    [Theory]
    [InlineData(Departure.Crashed, "отправитель не дождался ответа")]
    [InlineData(Departure.Left, "отправитель не дождался ответа")]
    [InlineData(Departure.Unreachable, "отправитель не дождался ответа")]
    [InlineData(Departure.GaveUpAfterAnswer, "отправитель закрыл соединение, не завершив передачу")]
    public async Task Accepting_a_stale_offer_names_the_reason(Departure departure, string reason)
    {
        var outcome = await AnswerToVanishedSenderAsync(departure, TransferDecision.Accept(Downloads));

        Assert.Equal(TransferState.Failed, outcome.State);
        Assert.Equal(reason, outcome.Error);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(Downloads, "Алиса")));
    }

    [Theory]
    [InlineData(Departure.Crashed)]
    [InlineData(Departure.Left)]
    [InlineData(Departure.Unreachable)]
    public async Task Declining_a_stale_offer_is_still_a_decline(Departure departure)
    {
        var outcome = await AnswerToVanishedSenderAsync(departure, TransferDecision.Decline("не сегодня"));

        Assert.Equal(TransferState.Declined, outcome.State);
        Assert.Equal("не сегодня", outcome.Error);
    }

    [Fact]
    public async Task Sender_that_escapes_the_destination_is_refused()
    {
        Directory.CreateDirectory(Downloads);

        await using var alice = new ChatEngine { LocalDisplayName = "Злоумышленник" };
        await using var bob = new ChatEngine { LocalDisplayName = "Боб" };

        bob.TransferDecider = (_, _) => Task.FromResult(TransferDecision.Accept(Downloads));

        await StartAndIntroduceAsync(alice, bob);

        var progress = await alice.SendAsync(bob.LocalId, new HostileSource(), TestToken);

        Assert.Equal(TransferState.Failed, progress.State);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(Downloads, "Злоумышленник")));
        Assert.False(File.Exists(Path.Combine(_sandbox, "побег.txt")), "запись ушла за пределы папки назначения");
    }

    /// <summary>
    /// Собеседника, пропавшего молча, на одной машине не изобразить: соединение за него
    /// закроет система. Поэтому проверяется, что системе велено его искать — и только
    /// во время пересылки, а не пока получатель думает.
    /// </summary>
    [Fact]
    public async Task Both_sides_watch_for_a_silent_peer_once_accepted()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen();

        using var sending = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await sending.ConnectAsync(listener.LocalEndPoint!, TestToken);
        using var receiving = await listener.AcceptAsync(TestToken);

        await using var senderStream = new NetworkStream(sending, ownsSocket: false);
        await using var receiverStream = new NetworkStream(receiving, ownsSocket: false);

        var id = Guid.NewGuid();
        var source = new ThrottledSource("фото.jpg", 1024, TimeSpan.Zero);
        var send = TransferSender.RunAsync(
            senderStream, id, source, new TransferSummary(1, 1, 1024), _ => { }, _ => { }, TestToken);

        var offer = Assert.IsType<TransferOfferFrame>(await FrameCodec.ReadAsync(receiverStream, TestToken));
        Assert.False(IsWatched(sending));
        Assert.False(IsWatched(receiving));

        await TransferReceiver.AnswerAsync(
            receiverStream, new TransferDecisionFrame { TransferId = id, Accepted = true }, TestToken);
        await TransferReceiver.RunAsync(receiverStream, offer, _sandbox, _ => { }, _ => { }, TestToken);
        await FrameCodec.WriteAsync(receiverStream, new AckFrame { MessageId = id }, TestToken);
        await send.WaitAsync(Patience, TestToken);

        Assert.True(IsWatched(sending));
        Assert.True(IsWatched(receiving));

        static bool IsWatched(Socket socket) =>
            (int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)! != 0
            && (int)socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime)! == 30;
    }

    [Theory]
    [InlineData(SocketError.TimedOut)]
    [InlineData(SocketError.NetworkReset)]
    [InlineData(SocketError.HostUnreachable)]
    [InlineData(SocketError.HostDown)]
    public void A_vanished_peer_is_named_in_plain_words(SocketError code)
    {
        // Так ошибку сокета заворачивает NetworkStream.
        var error = new IOException("Unable to read data", new SocketException((int)code));

        Assert.Equal(TransferLiveness.PeerGone, TransferLiveness.Describe(error));
    }

    [Fact]
    public void Other_failures_keep_their_own_reason()
    {
        var reset = new IOException("сброс", new SocketException((int)SocketError.ConnectionReset));
        var explained = new ProtocolException(
            TransferReceiver.SenderGone,
            new IOException("таймаут", new SocketException((int)SocketError.TimedOut)));

        Assert.Equal("сброс", TransferLiveness.Describe(reset));
        Assert.Equal("диск полон", TransferLiveness.Describe(new IOException("диск полон")));
        Assert.Equal(TransferReceiver.SenderGone, TransferLiveness.Describe(explained));
    }

    [Fact]
    public async Task Transfer_does_not_block_the_chat()
    {
        Directory.CreateDirectory(Downloads);

        await using var alice = new ChatEngine { LocalDisplayName = "Алиса" };
        await using var bob = new ChatEngine { LocalDisplayName = "Боб" };

        bob.TransferDecider = (_, _) => Task.FromResult(TransferDecision.Accept(Downloads));

        await StartAndIntroduceAsync(alice, bob);

        // Подписываемся после знакомства, иначе поймаем приветственное сообщение.
        var heard = new TaskCompletionSource<ChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        bob.MessageReceived += m => heard.TrySetResult(m);

        var source = new ThrottledSource("долгий.bin", 8 * 1024 * 1024, TimeSpan.FromMilliseconds(30));
        var send = alice.SendAsync(bob.LocalId, source, TestToken);

        // Пока идёт передача, переписка обязана работать: на то и отдельное соединение.
        var sent = await alice.SendTextAsync(bob.LocalId, "я пока пишу", TestToken);

        Assert.Equal(MessageState.Delivered, sent.State);
        Assert.Equal("я пока пишу", (await heard.Task.WaitAsync(Patience)).Text);

        Assert.Equal(TransferState.Completed, (await send.WaitAsync(Patience)).State);
    }

    private static CancellationToken TestToken => CancellationToken.None;

    /// <summary>Строит дерево из случаев, на которых обычно и ломается передача папок.</summary>
    private static Dictionary<string, byte[]?> BuildAwkwardTree(string root)
    {
        var expected = new Dictionary<string, byte[]?>();

        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "пустая папка"));
        expected["пустая папка"] = null;

        Add("файл.txt", RandomNumberGenerator.GetBytes(1000));
        Add("нулевой.bin", []);
        Add("имя с пробелами.и.точками.txt", RandomNumberGenerator.GetBytes(64));
        Add("вложенная/один.dat", RandomNumberGenerator.GetBytes(128 * 1024));
        Add("вложенная/ещё/два.dat", RandomNumberGenerator.GetBytes(4096));

        var deep = string.Join('/', Enumerable.Range(1, 10).Select(i => $"уровень{i}"));
        Add($"{deep}/глубокий.txt", RandomNumberGenerator.GetBytes(16));

        return expected;

        void Add(string relative, byte[] bytes)
        {
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
            expected[relative] = bytes;
        }
    }

    /// <summary>Отправляет от Алисы Бобу. Возвращает итог у Алисы и то, куда принятое легло у Боба.</summary>
    private async Task<(TransferProgress Progress, string Received)> SendAsync(
        string what,
        Func<ChatEngine, Func<PeerId, string, CancellationToken, Task<TransferProgress>>> pick)
    {
        Directory.CreateDirectory(Downloads);

        await using var alice = new ChatEngine { LocalDisplayName = "Алиса" };
        await using var bob = new ChatEngine { LocalDisplayName = "Боб" };

        string? destination = null;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        bob.TransferDecider = (_, _) => Task.FromResult(TransferDecision.Accept(Downloads));
        bob.TransferChanged += p =>
        {
            if (p.State != TransferState.Completed)
                return;

            destination = p.DestinationPath;
            completed.TrySetResult();
        };

        await StartAndIntroduceAsync(alice, bob);

        var progress = await pick(alice)(bob.LocalId, what, TestToken);

        await completed.Task.WaitAsync(Patience);

        Assert.NotNull(destination);
        return (progress, destination!);
    }

    /// <summary>
    /// Предлагает Бобу файл, пропадает указанным образом и возвращает итог передачи у Боба,
    /// ответившего на такое предложение.
    /// </summary>
    /// <remarks>
    /// Отправитель самодельный: настоящий движок, закрываясь, закрывает соединение штатно,
    /// и сброса — того, что остаётся от убитого процесса, — от него не добиться.
    /// </remarks>
    private static async Task<TransferProgress> AnswerToVanishedSenderAsync(
        Departure departure,
        TransferDecision decision)
    {
        await using var bob = new ChatEngine { LocalDisplayName = "Боб" };

        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<TransferDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        bob.TransferDecider = (_, _) =>
        {
            asked.TrySetResult();
            return answer.Task;
        };

        var outcome = new TaskCompletionSource<TransferProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        bob.TransferChanged += p =>
        {
            if (p.State is not (TransferState.Offered or TransferState.Running))
                outcome.TrySetResult(p);
        };

        await bob.StartAsync();

        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, bob.ListenPort, TestToken);
        await using var stream = new NetworkStream(socket, ownsSocket: false);

        await FrameCodec.WriteAsync(
            stream,
            new IdentifyFrame { PeerId = PeerId.New(), DisplayName = "Алиса", ListenPort = 9 },
            TestToken);
        Assert.IsType<IdentifyFrame>(await FrameCodec.ReadAsync(stream, TestToken));

        await FrameCodec.WriteAsync(
            stream,
            new TransferOfferFrame
            {
                TransferId = Guid.NewGuid(),
                RootName = "отчёт.txt",
                IsDirectory = false,
                EntryCount = 1,
                FileCount = 1,
                TotalBytes = 6,
            },
            TestToken);

        await asked.Task.WaitAsync(Patience);

        if (departure is Departure.Crashed or Departure.Left)
        {
            Leave(abruptly: departure is Departure.Crashed);

            // Ответ — заведомо после ухода: конец соединения должен успеть дойти до Боба.
            await Task.Delay(200, TestToken);
            answer.SetResult(decision);
        }
        else
        {
            answer.SetResult(decision);
            await FrameCodec.ReadAsync(stream, TestToken);
            Leave(abruptly: departure is Departure.Unreachable);
        }

        return await outcome.Task.WaitAsync(Patience);

        void Leave(bool abruptly)
        {
            // Нулевое ожидание при закрытии и есть сброс вместо штатного завершения.
            if (abruptly)
                socket.LingerState = new LingerOption(true, 0);

            socket.Dispose();
        }
    }

    /// <summary>Знакомит движки напрямую по адресу, чтобы тест не зависел от обнаружения.</summary>
    private static async Task StartAndIntroduceAsync(ChatEngine alice, ChatEngine bob)
    {
        await alice.StartAsync();
        await bob.StartAsync();

        var hello = await alice.SendTextToAsync(
            new IPEndPoint(IPAddress.Loopback, bob.ListenPort),
            "знакомство",
            TestToken);

        Assert.Equal(MessageState.Delivered, hello.State);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + Patience;

        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return;

            await Task.Delay(50, TestToken);
        }

        Assert.Fail(because);
    }

    /// <summary>Источник, отдающий байты порциями с паузой: нужен, чтобы успеть отменить.</summary>
    private sealed class ThrottledSource(string name, long size, TimeSpan delayPerChunk) : ITransferSource
    {
        public string RootName => name;

        public bool IsDirectory => false;

        public Task<TransferSummary> ScanAsync(CancellationToken ct) =>
            Task.FromResult(new TransferSummary(1, 1, size));

        public async IAsyncEnumerable<SourceEntry> EnumerateAsync([EnumeratorCancellation] CancellationToken ct)
        {
            yield return new SourceEntry
            {
                RelativePath = name,
                IsDirectory = false,
                Size = size,
                Open = _ => ValueTask.FromResult<Stream>(new SlowStream(size, delayPerChunk)),
            };

            await Task.CompletedTask;
        }
    }

    /// <summary>
    /// Файл, подросший между предложением и отправкой: в сводке один размер, у открытого — больше.
    /// </summary>
    private sealed class GrowingSource(string name, long declared, long actual) : ITransferSource
    {
        public string RootName => name;

        public bool IsDirectory => false;

        public Task<TransferSummary> ScanAsync(CancellationToken ct) =>
            Task.FromResult(new TransferSummary(1, 1, declared));

        public async IAsyncEnumerable<SourceEntry> EnumerateAsync([EnumeratorCancellation] CancellationToken ct)
        {
            yield return new SourceEntry
            {
                RelativePath = name,
                IsDirectory = false,
                Size = declared,
                Open = _ => ValueTask.FromResult<Stream>(new SlowStream(actual, TimeSpan.Zero)),
            };

            await Task.CompletedTask;
        }
    }

    private sealed class SlowStream(long length, TimeSpan delay) : Stream
    {
        private long _position;

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => length;

        public override long Position
        {
            get => _position;
            set => _position = value;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await Task.Delay(delay, ct);

            var remaining = length - _position;
            if (remaining <= 0)
                return 0;

            var count = (int)Math.Min(buffer.Length, remaining);
            buffer.Span[..count].Fill(0xAB);
            _position += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override long Seek(long offset, SeekOrigin origin) => _position;

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Отправитель, пытающийся записать за пределы папки назначения.</summary>
    private sealed class HostileSource : ITransferSource
    {
        public string RootName => "подарок";

        public bool IsDirectory => true;

        public Task<TransferSummary> ScanAsync(CancellationToken ct) =>
            Task.FromResult(new TransferSummary(2, 1, 8));

        public async IAsyncEnumerable<SourceEntry> EnumerateAsync([EnumeratorCancellation] CancellationToken ct)
        {
            yield return new SourceEntry { RelativePath = "подарок", IsDirectory = true, Size = 0 };

            yield return new SourceEntry
            {
                RelativePath = "../../побег.txt",
                IsDirectory = false,
                Size = 8,
                Open = _ => ValueTask.FromResult<Stream>(new MemoryStream(new byte[8])),
            };

            await Task.CompletedTask;
        }
    }
}
