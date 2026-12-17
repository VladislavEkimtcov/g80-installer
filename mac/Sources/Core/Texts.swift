// Every user-visible string. They are not retyped here: spec/texts.json is exported from the reference's
// texts.py (tools/parity.py --export) and copied into the app's Resources, so the wording is the same
// in every port by construction. The tests check that the file still matches texts.py.
import Foundation

// feature: texts.all
enum Texts {
    /// Tests point this at spec/texts.json directly.
    static var overridePath: String?

    static let table: [String: String] = {
        let path = overridePath ?? Bundle.main.path(forResource: "texts", ofType: "json") ?? ""
        guard let d = try? FS.readData(path), let obj = (try? JSON.parse(d)) as? [String: String] else {
            return [:]
        }
        return obj
    }()

    /// t(key, name=...): Python str.format with named fields only.
    static func t(_ key: String, _ args: [String: String] = [:]) -> String {
        var s = table[key] ?? key
        for (k, v) in args {
            s = s.replacingOccurrences(of: "{\(k)}", with: v)
        }
        return s
    }
}

func t(_ key: String, _ args: [String: String] = [:]) -> String {
    return Texts.t(key, args)
}
