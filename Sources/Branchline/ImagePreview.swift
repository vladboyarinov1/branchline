import SwiftUI
import ImageIO

struct ImagePair: Sendable {
    let before: CGImage?
    let after: CGImage?
    static let limit = 16 * 1024 * 1024

    static func supports(_ path: String) -> Bool {
        ["png","jpg","jpeg","gif","bmp","webp","tif","tiff","ico","heic","avif","svg"].contains((path as NSString).pathExtension.lowercased())
    }

    static func working(_ root: URL, _ path: String) -> CGImage? {
        try? ProjectFileSystem.withParent(root: root, path: path) { parent, name in
            let fd = openat(parent, name, O_RDONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC)
            guard fd >= 0 else { return nil }
            let handle = FileHandle(fileDescriptor: fd, closeOnDealloc: true)
            defer { try? handle.close() }
            var info = stat()
            guard fstat(fd, &info) == 0, info.st_mode & S_IFMT == S_IFREG, info.st_size <= limit,
                  let data = try handle.read(upToCount: limit + 1) else { return nil }
            return decode(data, path)
        }
    }

    static func decode(_ data: Data, _ path: String) -> CGImage? {
        guard !Task.isCancelled, !data.isEmpty, data.count <= limit else { return nil }
        if path.lowercased().hasSuffix(".svg") {
            guard data.count <= 2_097_152, let text = String(data: data, encoding: .utf8)?.lowercased(),
                  text.contains("<svg"), !text.contains("<!doctype"), !text.contains("<!entity"),
                  !text.contains("<script"), !text.contains("<foreignobject"), !text.contains("@import"),
                  !text.contains("<?xml-stylesheet"), !text.contains("<image"),
                  text.range(of: #"href\s*=\s*['"]\s*[^#]|url\s*\(\s*['"]?\s*[^#'"\s]"#, options: .regularExpression) == nil,
                  let image = NSImage(data: data), (0.001...1000000).contains(image.size.width), (0.001...1000000).contains(image.size.height) else { return nil }
            let scale = 1536 / max(image.size.width, image.size.height)
            guard let canvas = CGContext(data: nil, width: max(1, Int(image.size.width * scale)),
                height: max(1, Int(image.size.height * scale)), bitsPerComponent: 8, bytesPerRow: 0,
                space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return nil }
            NSGraphicsContext.saveGraphicsState()
            defer { NSGraphicsContext.restoreGraphicsState() }
            NSGraphicsContext.current = NSGraphicsContext(cgContext: canvas, flipped: false)
            image.draw(in: CGRect(x: 0, y: 0, width: canvas.width, height: canvas.height))
            return canvas.makeImage()
        }
        guard let source = CGImageSourceCreateWithData(data as CFData, nil),
              let props = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
              let w = props[kCGImagePropertyPixelWidth] as? Int, let h = props[kCGImagePropertyPixelHeight] as? Int,
              w > 0, h > 0, w <= 64_000_000 / h else { return nil }
        return CGImageSourceCreateThumbnailAtIndex(source, 0, [
            kCGImageSourceCreateThumbnailFromImageAlways: true, kCGImageSourceCreateThumbnailWithTransform: true,
            kCGImageSourceThumbnailMaxPixelSize: 1600] as CFDictionary)
    }

    static func load(_ target: FileFocus, git: Git) async -> Self {
        let path = target.file.path
        let old = target.file.originalPath ?? path
        let revisions: (String?, String?)
        switch target.context {
        case .working(let unborn): revisions = (unborn ? nil : "HEAD", nil)
        case .staged: revisions = ("HEAD", "")
        case .unstaged: revisions = ("", nil)
        case .commit(let id): revisions = (id + "^1", id)
        case .comparison(let ref): revisions = ("HEAD", ref)
        }
        func blob(_ ref: String, _ name: String) async -> CGImage? {
            guard !Task.isCancelled, let bytes = try? await git.imageBlob(ref, name) else { return nil }
            return decode(bytes, name)
        }
        var left: CGImage?
        if let ref = revisions.0 { left = await blob(ref, target.context == .unstaged ? path : old) }
        let right: CGImage?
        if let ref = revisions.1 { right = await blob(ref, path) }
        else { right = working(git.root, path) }
        return Self(before: left, after: right)
    }
}

struct ImagePane: View {
    let image: CGImage?
    let label: String
    var body: some View {
        VStack(spacing: 0) {
            Text(label).font(.system(size: 12)).lineLimit(1).truncationMode(.middle)
                .frame(maxWidth: .infinity, alignment: .leading).padding(10).background(Palette.control)
            if let image {
                Image(decorative: image, scale: 1).resizable().scaledToFit().padding(16)
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
                    .background(Color.gray.opacity(0.35))
            } else {
                Text("No preview").foregroundStyle(Palette.muted).frame(maxWidth: .infinity, maxHeight: .infinity)
            }
        }
        .clipped()
    }
}

struct ProjectPicture: View {
    let root: URL
    let path: String
    @State private var image: CGImage?
    var body: some View {
        ImagePane(image: image, label: path).task {
            let result = await Task.detached { ImagePair.working(root, path) }.value
            if !Task.isCancelled { image = result }
        }
    }
}
