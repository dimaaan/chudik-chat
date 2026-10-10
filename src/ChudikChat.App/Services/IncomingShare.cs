using ChudikChat.Core.Transfer;

namespace ChudikChat.App.Services;

/// <summary>
/// То, чем поделились с Чудиком из другого приложения через «Поделиться».
/// </summary>
/// <remarks>
/// Файлы — уже готовые источники передачи, а не пути: на Android у них нет пути вовсе,
/// только адрес content://. Платформенное остаётся в платформенной папке, а модель
/// видит то же, что и движок.
/// </remarks>
/// <param name="Files">Каждый файл уйдёт своей передачей. Может быть пустым, если поделились одним текстом.</param>
/// <param name="Text">Текст или ссылка. null, если его не было.</param>
public sealed record IncomingShare(IReadOnlyList<ITransferSource> Files, string? Text);
