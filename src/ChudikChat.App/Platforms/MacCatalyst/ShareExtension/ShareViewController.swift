import AppKit

/// «Поделиться» → «Чудик» на macOS.
///
/// Своего окна у расширения нет: оно открывает полученные файлы самим Чудиком — тем же
/// путём, что «Открыть с помощью», — и сразу завершается. Кому отправить, спрашивает уже
/// Чудик. Файлы при этом не копируются: он читает их там, где они лежат.
///
/// На Swift, а не на C#: расширение — отдельный процесс, и ради этих строк пришлось бы
/// класть в сборку и запускать вторую среду исполнения .NET. Собирает его цель
/// BuildShareExtension в ChudikChat.App.csproj.
@objc(ShareViewController)
final class ShareViewController: NSViewController {
    private var started = false

    override func loadView() {
        view = NSView(frame: NSRect(x: 0, y: 0, width: 1, height: 1))
    }

    override func viewDidAppear() {
        super.viewDidAppear()

        guard !started else { return }
        started = true

        let items = extensionContext?.inputItems as? [NSExtensionItem] ?? []
        let attachments = items.flatMap { $0.attachments ?? [] }

        Task { @MainActor in
            do {
                var files: [URL] = []
                for attachment in attachments {
                    files.append(try await Self.fileURL(of: attachment))
                }

                try await Self.openInChudik(files)
                extensionContext?.completeRequest(returningItems: nil)
            } catch {
                // Молча закрыться нельзя: человек решил бы, что файлы ушли.
                let alert = NSAlert()
                alert.messageText = "Не удалось передать файлы Чудику"
                alert.informativeText = error.localizedDescription
                alert.runModal()
                extensionContext?.cancelRequest(withError: error)
            }
        }
    }

    private static func fileURL(of attachment: NSItemProvider) async throws -> URL {
        try await withCheckedThrowingContinuation { continuation in
            _ = attachment.loadObject(ofClass: URL.self) { url, error in
                if let url, url.isFileURL {
                    continuation.resume(returning: url)
                } else {
                    continuation.resume(throwing: error ?? CocoaError(.fileReadUnknown))
                }
            }
        }
    }

    /// Открывает именно тот Чудик, внутри которого лежит расширение: на машине
    /// разработчика их бывает несколько, и по идентификатору система выбрала бы любой.
    private static func openInChudik(_ files: [URL]) async throws {
        // Чудик.app/Contents/PlugIns/ChudikShare.appex
        let app = Bundle.main.bundleURL
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()

        _ = try await NSWorkspace.shared.open(files, withApplicationAt: app, configuration: .init())
    }
}
