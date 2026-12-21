// The picture behind the icons in the .dmg window: "drag the app onto Applications", with an arrow.
//
//   swift mac/tools/dmg_background.swift <out.png> <scale 1|2>
//
// mac/tools/make_dmg_layout.sh draws it at 1x and 2x and joins them into mac/Resources/dmg/background.tiff
// (tiffutil -cathidpicheck), so the window is sharp on Retina screens. Window content: 640 x 420 points.
// Icon centres on screen (from the top left): the app at (170, 205), Applications at (470, 205). Finder is
// given positions 45 pt higher (make_dmg_layout.sh); keep the two in step.
import AppKit

let W: CGFloat = 640, H: CGFloat = 420
let args = CommandLine.arguments
guard args.count == 3, let scale = Double(args[2]) else {
    FileHandle.standardError.write("usage: dmg_background.swift <out.png> <scale>\n".data(using: .utf8)!)
    exit(2)
}
let s = CGFloat(scale)
let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: Int(W * s), pixelsHigh: Int(H * s),
                           bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
                           colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
rep.size = NSSize(width: W, height: H)
NSGraphicsContext.saveGraphicsState()
NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: rep)
let ctx = NSGraphicsContext.current!.cgContext

// background: a quiet light gradient (Finder draws the icon labels in dark text)
let top = NSColor(calibratedRed: 0.97, green: 0.97, blue: 0.98, alpha: 1)
let bottom = NSColor(calibratedRed: 0.89, green: 0.90, blue: 0.93, alpha: 1)
NSGradient(starting: bottom, ending: top)!.draw(in: NSRect(x: 0, y: 0, width: W, height: H), angle: 90)

// AppKit draws from the bottom left; Finder places icons from the top left
func fromTop(_ y: CGFloat) -> CGFloat { H - y }

func text(_ str: String, size: CGFloat, weight: NSFont.Weight, color: NSColor, centreY: CGFloat) {
    let para = NSMutableParagraphStyle()
    para.alignment = .center
    let attrs: [NSAttributedString.Key: Any] = [.font: NSFont.systemFont(ofSize: size, weight: weight),
                                                 .foregroundColor: color, .paragraphStyle: para]
    let h = (str as NSString).size(withAttributes: attrs).height
    (str as NSString).draw(in: NSRect(x: 0, y: fromTop(centreY) - h / 2, width: W, height: h), withAttributes: attrs)
}

let ink = NSColor(calibratedRed: 0.13, green: 0.15, blue: 0.20, alpha: 1)
let soft = NSColor(calibratedRed: 0.36, green: 0.39, blue: 0.46, alpha: 1)
text("Drag G80 Apps onto Applications", size: 24, weight: .semibold, color: ink, centreY: 52)
text("Then open G80 Apps from your Applications folder.", size: 16, weight: .regular, color: soft, centreY: 360)

// the arrow, between the two icons (128 pt icons: 64 pt to each side of a centre)
let y = fromTop(205)
let x0: CGFloat = 170 + 64 + 22, x1: CGFloat = 470 - 64 - 22
let accent = NSColor(calibratedRed: 0.20, green: 0.42, blue: 0.86, alpha: 1)
ctx.setStrokeColor(accent.cgColor)
ctx.setFillColor(accent.cgColor)
ctx.setLineWidth(9)
ctx.setLineCap(.round)
ctx.move(to: CGPoint(x: x0, y: y))
ctx.addLine(to: CGPoint(x: x1 - 20, y: y))
ctx.strokePath()
ctx.move(to: CGPoint(x: x1 + 6, y: y))
ctx.addLine(to: CGPoint(x: x1 - 26, y: y + 22))
ctx.addLine(to: CGPoint(x: x1 - 26, y: y - 22))
ctx.closePath()
ctx.fillPath()

NSGraphicsContext.restoreGraphicsState()
let png = rep.representation(using: .png, properties: [:])!
try! png.write(to: URL(fileURLWithPath: args[1]))
