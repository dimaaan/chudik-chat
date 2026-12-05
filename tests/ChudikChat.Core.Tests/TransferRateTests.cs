using ChudikChat.Core.Transfer;

namespace ChudikChat.Core.Tests;

public class TransferRateTests
{
    private const long MiB = 1L << 20;

    /// <summary>Погрешность сравнения скорости, байт в секунду: доли от деления, не больше.</summary>
    private const double Tolerance = 1;

    [Fact]
    public void Nothing_is_known_before_the_first_byte()
    {
        var rate = new TransferRate();
        Assert.Null(rate.BytesPerSecond(At(10)));

        // У отправителя «идёт» начинается до решения получателя, а тот думает сколько хочет.
        rate.Add(At(0), 0);
        rate.Add(At(30), 0);

        Assert.Null(rate.BytesPerSecond(At(60)));
        Assert.Null(rate.Remaining(At(60), 100 * MiB));
    }

    [Fact]
    public void Steady_transfer_shows_its_speed_and_what_is_left()
    {
        var rate = new TransferRate();
        Flow(rate, bytes: 0, fromMs: 0, toMs: 3_000, bytesPerSecond: 10 * MiB);

        Assert.Equal(10 * MiB, Speed(rate, At(3)), Tolerance);

        // Пройдено 30 из 100: ещё 70 при десяти в секунду.
        Assert.Equal(7, rate.Remaining(At(3), 100 * MiB)!.Value.TotalSeconds, 0.01);
    }

    [Fact]
    public void First_second_is_too_early_to_judge()
    {
        var rate = new TransferRate();
        Flow(rate, bytes: 0, fromMs: 0, toMs: 1_100, bytesPerSecond: 10 * MiB);

        // Первый отчёт с байтами — на 0,1 с: к 1,0 с прошло меньше секунды.
        Assert.Null(rate.BytesPerSecond(At(1.0)));
        Assert.Null(rate.Remaining(At(1.0), 100 * MiB));

        Assert.Equal(10 * MiB, Speed(rate, At(1.1)), Tolerance);
    }

    [Fact]
    public void Wait_for_the_decision_does_not_drag_the_speed_down()
    {
        var rate = new TransferRate();
        rate.Add(At(0), 0);

        // Получатель думал минуту, затем три секунды по 10 МиБ/с.
        Flow(rate, bytes: 0, fromMs: 60_000, toMs: 63_000, bytesPerSecond: 10 * MiB);

        Assert.Equal(10 * MiB, Speed(rate, At(63)), Tolerance);
    }

    [Fact]
    public void Stalled_transfer_slows_down_to_zero_and_loses_its_estimate()
    {
        var rate = new TransferRate();
        Flow(rate, bytes: 0, fromMs: 0, toMs: 10_000, bytesPerSecond: 10 * MiB);

        Assert.Equal(10 * MiB, Speed(rate, At(10)), Tolerance);

        // Полокна без отчётов: в окне [7,5; 12,5] байты шли только первую половину.
        Assert.Equal(5 * MiB, Speed(rate, At(12.5)), Tolerance);
        Assert.NotNull(rate.Remaining(At(12.5), 200 * MiB));

        // Целое окно без отчётов — стоит.
        Assert.Equal(0.0, Speed(rate, At(15)));
        Assert.Null(rate.Remaining(At(15), 200 * MiB));
        Assert.Equal(0.0, Speed(rate, At(600)));
    }

    [Fact]
    public void Resumed_transfer_is_not_held_back_by_the_stall()
    {
        var rate = new TransferRate();
        var bytes = Flow(rate, bytes: 0, fromMs: 0, toMs: 10_000, bytesPerSecond: 10 * MiB);

        // Тридцать секунд простоя, затем пять секунд на прежней скорости.
        Flow(rate, bytes, fromMs: 40_000, toMs: 45_000, bytesPerSecond: 10 * MiB);

        // Окно [40; 45] целиком после простоя. Отсчёт от последнего отчёта перед ним,
        // то есть от 10 с, дал бы 50 МиБ за 35 секунд — меньше полутора в секунду.
        Assert.Equal(10 * MiB, Speed(rate, At(45)), Tolerance);
    }

    [Fact]
    public void Memory_does_not_grow_with_the_transfer()
    {
        var rate = new TransferRate();

        // Час по десять отчётов в секунду — 36 000 отчётов.
        Flow(rate, bytes: 0, fromMs: 0, toMs: 3_600_000, bytesPerSecond: 10 * MiB);

        // Пятьдесят в окне и последний перед ним.
        Assert.InRange(rate.SampleCount, 1, 51);
        Assert.Equal(10 * MiB, Speed(rate, At(3_600)), Tolerance);
    }

    [Theory]
    // Всё пройдено, передача ждёт подтверждения.
    [InlineData(30L)]
    // Объём в предложении предварительный, а файл успел вырасти.
    [InlineData(20L)]
    public void Nothing_left_means_no_estimate(long totalMiB)
    {
        var rate = new TransferRate();
        Flow(rate, bytes: 0, fromMs: 0, toMs: 3_000, bytesPerSecond: 10 * MiB);

        Assert.Null(rate.Remaining(At(3), totalMiB * MiB));
    }

    [Fact]
    public void Hopeless_estimate_does_not_overflow()
    {
        var rate = new TransferRate();

        // Десять байт в секунду, а впереди больше, чем бывает на дисках.
        Flow(rate, bytes: 0, fromMs: 0, toMs: 3_000, bytesPerSecond: 10);

        var remaining = rate.Remaining(At(3), long.MaxValue);

        Assert.NotNull(remaining);
        Assert.Equal("осталось больше суток", Readable(TransferRate.RemainingText(remaining.Value)));
    }

    [Theory]
    [InlineData(0.2, "осталось 1 с")]
    [InlineData(1.0, "осталось 1 с")]
    [InlineData(44.4, "осталось 44 с")]
    [InlineData(59.4, "осталось 59 с")]
    // Шестидесяти секунд не бывает: это уже минута.
    [InlineData(59.5, "осталось 1 мин")]
    // К ближайшей минуте, а не вверх.
    [InlineData(89.0, "осталось 1 мин")]
    [InlineData(90.0, "осталось 2 мин")]
    [InlineData(3_569.0, "осталось 59 мин")]
    // Шестидесяти минут тоже.
    [InlineData(3_570.0, "осталось 1 ч")]
    [InlineData(4_800.0, "осталось 1 ч 20 мин")]
    [InlineData(86_369.0, "осталось 23 ч 59 мин")]
    [InlineData(86_370.0, "осталось больше суток")]
    [InlineData(31_536_000.0, "осталось больше суток")]
    public void Remaining_time_reads_like_a_clock(double seconds, string expected) =>
        Assert.Equal(expected, Readable(TransferRate.RemainingText(At(seconds))));

    [Theory]
    [InlineData(12.0)]
    [InlineData(180.0)]
    [InlineData(4_800.0)]
    [InlineData(200_000.0)]
    public void Remaining_time_wraps_only_as_a_whole(double seconds) =>
        Assert.DoesNotContain(' ', TransferRate.RemainingText(At(seconds)));

    /// <summary>Неразрывные пробелы — обычными, чтобы ожидаемое читалось глазами.</summary>
    private static string Readable(string text) => text.Replace('\u00A0', ' ');

    /// <summary>Через такты, а не FromSeconds: тот отбрасывает дробный такт, и 1,1 с могли бы стать 1,0999999.</summary>
    private static TimeSpan At(double seconds) =>
        TimeSpan.FromTicks((long)Math.Round(seconds * TimeSpan.TicksPerSecond));

    private static double Speed(TransferRate rate, TimeSpan now)
    {
        var speed = rate.BytesPerSecond(now);
        Assert.NotNull(speed);
        return speed.Value;
    }

    /// <summary>
    /// Отчёты раз в сто миллисекунд, как их пропускает движок, на постоянной скорости:
    /// первый — через сто миллисекунд после <paramref name="fromMs"/>, последний — ровно
    /// в <paramref name="toMs"/>. Возвращает, сколько пройдено к концу.
    /// </summary>
    private static long Flow(TransferRate rate, long bytes, int fromMs, int toMs, long bytesPerSecond)
    {
        for (var ms = fromMs + 100; ms <= toMs; ms += 100)
        {
            bytes += bytesPerSecond / 10;
            rate.Add(TimeSpan.FromMilliseconds(ms), bytes);
        }

        return bytes;
    }
}
