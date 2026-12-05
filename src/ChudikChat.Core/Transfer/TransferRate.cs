namespace ChudikChat.Core.Transfer;

/// <summary>
/// Скорость одной передачи и оценка того, сколько ей осталось, по отчётам о пройденном.
/// </summary>
/// <remarks>
/// Живёт в Core, а не в приложении, по той же причине, что и <see cref="Text.LinkScanner"/>:
/// это чистый расчёт, и его пограничные случаи — ожидание решения получателя до первого
/// байта, остановку посреди передачи, оценку на сутки вперёд — разбирают тесты, а не
/// проверки руками.
///
/// Скорость — средняя за последние <see cref="Window"/>, а не с начала передачи и не между
/// двумя соседними отчётами. Средняя с начала не замечала бы, что передача встала: после
/// часа на полной скорости минута простоя сдвигала бы её на пару процентов. Между соседними
/// отчётами — а их до десяти в секунду — число прыгало бы на каждом всплеске сети.
///
/// Пройденное известно только в моменты отчётов, и между ними оно считается неизменным.
/// Отсюда начало окна: если последний отчёт перед ним был давно, пройденное на начало окна —
/// то, что было в нём, а время отсчитывается от начала окна, а не от того отчёта. Иначе
/// передача, постоявшая двадцать секунд, ещё двадцать секунд после того, как пошла снова,
/// показывала бы скорость в несколько раз меньше настоящей.
///
/// Время приходит снаружи, а не читается здесь: так расчёт проверяется без ожидания. Часы
/// нужны монотонные — у приложения это <see cref="Environment.TickCount64"/>.
/// </remarks>
public sealed class TransferRate
{
    /// <summary>За сколько последних секунд усредняется скорость.</summary>
    /// <remarks>
    /// Столько же длится и спад до нуля, когда передача встала. Короче — число скачет вместе
    /// с wifi; длиннее — о том, что всё стоит, человек узнаёт слишком поздно.
    /// </remarks>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(5);

    /// <summary>Сколько передача должна идти, прежде чем о её скорости можно судить.</summary>
    /// <remarks>
    /// По первым долям секунды скорость не видна: у отправителя первые мегабайты уходят
    /// в буфер сокета разом, и по ним вышло бы в разы больше настоящей.
    /// </remarks>
    public static readonly TimeSpan Warmup = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Дальше этого оценки уже не различаются, а <see cref="TimeSpan"/> на них переполнился бы:
    /// гигабайты при скорости в пару байт в секунду — это тысячи лет.
    /// </summary>
    private static readonly TimeSpan Horizon = TimeSpan.FromDays(365);

    /// <summary>
    /// Отчёты за окно и ещё один, последний перед ним: от него берётся пройденное на начало окна.
    /// </summary>
    private readonly List<Sample> _samples = [];

    /// <summary>Когда пошли байты — первый отчёт с ненулевым пройденным.</summary>
    private TimeSpan _started;

    /// <summary>Сколько отчётов хранится сейчас. Для тестов: память не должна расти с длиной передачи.</summary>
    internal int SampleCount => _samples.Count;

    /// <summary>Записывает, сколько пройдено к моменту <paramref name="at"/>.</summary>
    /// <remarks>
    /// Отчёты до первого байта пропускаются. Передача в это время не идёт, а ждёт: у отправителя
    /// «идёт» начинается до решения получателя, а человек на той стороне может думать минутами.
    /// Посчитай мы это время, окно захватывало бы ожидание, и первые пять секунд скорость
    /// выходила бы заниженной — через секунду после первого байта впятеро.
    /// </remarks>
    public void Add(TimeSpan at, long transferredBytes)
    {
        if (_samples.Count == 0)
        {
            if (transferredBytes <= 0)
                return;

            _started = at;
        }

        _samples.Add(new Sample(at, transferredBytes));
        Forget(at);
    }

    /// <summary>
    /// Средняя скорость за последние <see cref="Window"/>, байт в секунду. <c>null</c> — судить
    /// пока не по чему: байты ещё не шли или идут меньше <see cref="Warmup"/>.
    /// </summary>
    /// <remarks>
    /// Встала передача — ноль наступает не сразу, а через окно: скорость спадает к нему
    /// по мере того, как окно уходит от последнего отчёта.
    /// </remarks>
    public double? BytesPerSecond(TimeSpan now)
    {
        if (_samples.Count == 0 || now - _started < Warmup)
            return null;

        Forget(now);

        var edge = now - Window;
        var first = _samples[0];
        var from = first.At > edge ? first.At : edge;
        var span = (now - from).TotalSeconds;

        return span > 0 ? (_samples[^1].Bytes - first.Bytes) / span : null;
    }

    /// <summary>
    /// Сколько ещё идти при нынешней скорости. <c>null</c> — неизвестно: скорость не видна или
    /// равна нулю, или пройдено уже всё и передача ждёт подтверждения.
    /// </summary>
    /// <remarks>
    /// Пройденное может и обогнать объём: он из предложения, то есть предварительный, а файл
    /// мог вырасти, пока до него дошла очередь. Тогда оценивать тоже нечего.
    /// </remarks>
    public TimeSpan? Remaining(TimeSpan now, long totalBytes)
    {
        var speed = BytesPerSecond(now);
        if (speed is not > 0)
            return null;

        var left = totalBytes - _samples[^1].Bytes;
        if (left <= 0)
            return null;

        var seconds = left / speed.Value;
        return seconds < Horizon.TotalSeconds ? TimeSpan.FromSeconds(seconds) : Horizon;
    }

    /// <summary>«осталось 45 с», «осталось 3 мин», «осталось 1 ч 20 мин», «осталось больше суток».</summary>
    /// <remarks>
    /// Секунды — только в последнюю минуту, дальше минуты: оценка обновляется каждую секунду,
    /// и секунды при часе в запасе менялись бы на каждом обновлении, ничего не сообщая.
    /// Округление к ближайшему, а не вверх: вверх и минута с секундой стала бы двумя.
    /// Больше суток не уточняется — с такой скоростью передачу всё равно не дождутся.
    ///
    /// Пробелы неразрывные. Подпись под полоской узкая, на телефоне она переносится, и фраза
    /// должна уходить на следующую строку целиком: не «20» в конце одной и «мин» в начале другой.
    /// </remarks>
    public static string RemainingText(TimeSpan remaining) => Clock(remaining).Replace(' ', '\u00A0');

    private static string Clock(TimeSpan remaining)
    {
        var seconds = (long)Math.Round(remaining.TotalSeconds, MidpointRounding.AwayFromZero);
        if (seconds < 60)
            return $"осталось {Math.Max(seconds, 1)} с";

        var minutes = (long)Math.Round(remaining.TotalMinutes, MidpointRounding.AwayFromZero);
        if (minutes < 60)
            return $"осталось {minutes} мин";

        if (minutes >= 24 * 60)
            return "осталось больше суток";

        var (hours, rest) = Math.DivRem(minutes, 60);
        return rest == 0 ? $"осталось {hours} ч" : $"осталось {hours} ч {rest} мин";
    }

    /// <summary>
    /// Забывает отчёты старше окна, кроме последнего перед ним: по нему считается начало окна.
    /// </summary>
    private void Forget(TimeSpan now)
    {
        var edge = now - Window;
        var keep = 0;

        while (keep + 1 < _samples.Count && _samples[keep + 1].At <= edge)
            keep++;

        if (keep > 0)
            _samples.RemoveRange(0, keep);
    }

    private readonly record struct Sample(TimeSpan At, long Bytes);
}
