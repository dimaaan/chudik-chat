using ChudikChat.Core.Transfer;

namespace ChudikChat.Core.Tests;

public sealed class ReceivedLayoutTests : IDisposable
{
    private readonly string _sandbox = Path.Combine(
        Path.GetTempPath(),
        "chudik-tests",
        Guid.NewGuid().ToString("N")[..8]);

    public ReceivedLayoutTests() => Directory.CreateDirectory(_sandbox);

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

    [Theory]
    [InlineData("фото.jpg", 1, false, "фото (1).jpg")]
    [InlineData("фото.jpg", 12, false, "фото (12).jpg")]
    // Номер — перед последним расширением, как у проводника.
    [InlineData("архив.tar.gz", 2, false, "архив.tar (2).gz")]
    [InlineData("README", 1, false, "README (1)")]
    // Имя целиком из расширения: « (1).gitignore» было бы хуже.
    [InlineData(".gitignore", 1, false, ".gitignore (1)")]
    // У папки точка в имени — не расширение.
    [InlineData("отпуск.2026", 1, true, "отпуск.2026 (1)")]
    public void Copies_are_numbered_like_explorer_does(string name, int number, bool isDirectory, string expected) =>
        Assert.Equal(expected, ReceivedLayout.NumberedName(name, number, isDirectory));

    [Fact]
    public void Peer_folder_is_named_after_the_peer() =>
        Assert.Equal(Path.Combine(_sandbox, "Вася_ телефон"), ReceivedLayout.PeerFolder(_sandbox, "Вася: телефон"));

    [Fact]
    public void Settling_never_touches_what_is_already_there()
    {
        var peer = Path.Combine(_sandbox, "Вася");
        Directory.CreateDirectory(peer);
        File.WriteAllText(Path.Combine(peer, "отчёт.pdf"), "старый");
        File.WriteAllText(Path.Combine(peer, "отчёт (1).pdf"), "тоже старый");

        var staging = ReceivedLayout.CreateStaging(peer, "отчёт.pdf");
        File.WriteAllText(Path.Combine(staging, "отчёт.pdf"), "новый");

        var placed = ReceivedLayout.Settle(staging, peer);

        Assert.Equal(Path.Combine(peer, "отчёт (2).pdf"), placed);
        Assert.Equal("новый", File.ReadAllText(placed));
        Assert.Equal("старый", File.ReadAllText(Path.Combine(peer, "отчёт.pdf")));
        Assert.Equal("тоже старый", File.ReadAllText(Path.Combine(peer, "отчёт (1).pdf")));
        Assert.False(Directory.Exists(staging), "промежуточная папка должна исчезнуть");
    }

    [Fact]
    public void Settled_folder_is_not_merged_into_a_namesake()
    {
        var peer = Path.Combine(_sandbox, "Вася");
        Directory.CreateDirectory(Path.Combine(peer, "отпуск"));
        File.WriteAllText(Path.Combine(peer, "отпуск", "море.jpg"), "старое");

        var staging = ReceivedLayout.CreateStaging(peer, "отпуск");
        Directory.CreateDirectory(Path.Combine(staging, "отпуск"));
        File.WriteAllText(Path.Combine(staging, "отпуск", "море.jpg"), "новое");

        var placed = ReceivedLayout.Settle(staging, peer);

        Assert.Equal(Path.Combine(peer, "отпуск (1)"), placed);
        Assert.Equal("новое", File.ReadAllText(Path.Combine(placed, "море.jpg")));
        Assert.Equal("старое", File.ReadAllText(Path.Combine(peer, "отпуск", "море.jpg")));
    }

    [Theory]
    [InlineData(false)]
    // Папки пустые нарочно: непустую rename не заместит и сам, а пустую — молча.
    [InlineData(true)]
    public void Namesakes_settled_at_once_all_survive(bool isDirectory)
    {
        const int Rounds = 50;
        const int Count = 4;

        for (var round = 0; round < Rounds; round++)
        {
            var peer = Path.Combine(_sandbox, $"Вася {round}");
            var stagings = new string[Count];

            for (var i = 0; i < Count; i++)
            {
                stagings[i] = ReceivedLayout.CreateStaging(peer, "фото.jpg");
                var entry = Path.Combine(stagings[i], "фото.jpg");

                if (isDirectory)
                    Directory.CreateDirectory(entry);
                else
                    File.WriteAllText(entry, $"{i}");
            }

            // Отдельные потоки и барьер: все переносы начинаются разом.
            using var start = new Barrier(Count);
            var placed = new string[Count];
            var errors = new Exception?[Count];
            var threads = Enumerable.Range(0, Count).Select(i => new Thread(() =>
            {
                start.SignalAndWait();
                try
                {
                    placed[i] = ReceivedLayout.Settle(stagings[i], peer);
                }
                catch (Exception e)
                {
                    errors[i] = e;
                }
            })).ToArray();

            foreach (var thread in threads)
                thread.Start();
            foreach (var thread in threads)
                thread.Join();

            Assert.All(errors, Assert.Null);
            Assert.Equal(Count, Directory.GetFileSystemEntries(peer).Length);
            Assert.Equal(Count, placed.Distinct().Count());

            if (!isDirectory)
                Assert.All(Enumerable.Range(0, Count), i => Assert.Equal($"{i}", File.ReadAllText(placed[i])));
        }
    }
}
