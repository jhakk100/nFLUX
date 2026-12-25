// Convert FE1's shared PNG into the standard 1x and 2x macOS icon representations.
import Foundation
import ImageIO

// Each ICNS element contains its four-byte type, big-endian total length and payload.
func element(_ type: String, _ payload: Data) -> Data {
    var data = Data(type.utf8)
    var size = UInt32(8 + payload.count).bigEndian
    withUnsafeBytes(of: &size) { data.append(contentsOf: $0) }
    data.append(payload)
    return data
}

guard CommandLine.arguments.count == 3 else {
    fatalError("Usage: swift icon.swift nFU-1024.png nflux.icns")
}
let png = try Data(contentsOf: URL(fileURLWithPath: CommandLine.arguments[1]))
guard let source = CGImageSourceCreateWithData(png as CFData, nil),
      CGImageSourceGetType(source) as String? == "public.png",
      let image = CGImageSourceCreateImageAtIndex(source, 0, nil),
      image.width == 1024, image.height == 1024 else {
    fatalError("Expected a 1024x1024 PNG")
}

var icons = Data()
for (pixels, types) in [(16, ["icp4"]), (32, ["icp5", "ic11"]), (64, ["ic12"]),
                        (128, ["ic07"]), (256, ["ic08", "ic13"]), (512, ["ic09", "ic14"])] {
    let options: [CFString: Any] = [kCGImageSourceCreateThumbnailFromImageAlways: true,
                                   kCGImageSourceThumbnailMaxPixelSize: pixels]
    let data = NSMutableData()
    guard let thumbnail = CGImageSourceCreateThumbnailAtIndex(source, 0, options as CFDictionary),
          let dest = CGImageDestinationCreateWithData(data, "public.png" as CFString, 1, nil)
        else { fatalError("Cannot resize icon") }
    CGImageDestinationAddImage(dest, thumbnail, nil)
    guard CGImageDestinationFinalize(dest) else { fatalError("Cannot encode icon") }
    for type in types { icons.append(element(type, data as Data)) }
}
icons.append(element("ic10", png))
try element("icns", icons).write(to: URL(fileURLWithPath: CommandLine.arguments[2]), options: .atomic)
