// On macOS, run swift appicon.swift from this directory to refresh the master.
import AppKit

let size = 1024
let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: size, pixelsHigh: size,
    bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
    colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: rep)!
let ctx = NSGraphicsContext.current!.cgContext
ctx.scaleBy(x: 4, y: 4)
func rgb(_ r: CGFloat, _ g: CGFloat, _ b: CGFloat) -> NSColor {
    NSColor(srgbRed: r / 255, green: g / 255, blue: b / 255, alpha: 1)
}
// The tile covers 93.75% of the canvas. Smooth corners level out at the edges.
let tile = NSBezierPath()
tile.move(to: NSPoint(x: 88, y: 8))
func corner(_ edge: (Int, Int), _ first: (Int, Int), _ second: (Int, Int), _ end: (Int, Int)) {
    func p(_ xy: (Int, Int)) -> NSPoint { NSPoint(x: xy.0, y: xy.1) }
    tile.line(to: p(edge))
    tile.curve(to: p(end), controlPoint1: p(first), controlPoint2: p(second))
}
corner((168, 8), (225, 8), (248, 31), (248, 88))
corner((248, 168), (248, 225), (225, 248), (168, 248))
corner((88, 248), (31, 248), (8, 225), (8, 168))
corner((8, 88), (8, 31), (31, 8), (88, 8))
tile.close()
NSGradient(starting: rgb(141, 141, 146), ending: rgb(160, 160, 165))!.draw(in: tile, angle: 90)
ctx.saveGState()
tile.addClip()
let rim = NSBezierPath(cgPath: tile.cgPath.copy(strokingWithWidth: 6, lineCap: .round, lineJoin: .round, miterLimit: 1))
NSGradient(starting: NSColor.white.withAlphaComponent(0.13),
           ending: NSColor.white.withAlphaComponent(0.5))!.draw(in: rim, angle: 90)
ctx.restoreGState()

let symbol = NSImage(systemSymbolName: "airpods.pro.gen3", accessibilityDescription: nil)
    ?? NSImage(systemSymbolName: "airpodspro", accessibilityDescription: nil)!
let config = NSImage.SymbolConfiguration(pointSize: 600, weight: .regular)
    .applying(.init(paletteColors: [rgb(248, 248, 249), rgb(201, 201, 205)]))
let image = symbol.withSymbolConfiguration(config)!
let scale = 225 / image.size.width
let box = NSRect(x: 128 - image.size.width * scale / 2, y: 132 - image.size.height * scale / 2,
                 width: image.size.width * scale, height: image.size.height * scale)
ctx.setShadow(offset: CGSize(width: 0, height: -3), blur: 10, color: NSColor.black.withAlphaComponent(0.16).cgColor)
image.draw(in: box)
try rep.representation(using: .png, properties: [:])!.write(to: URL(fileURLWithPath: "AppIcon.png"))
