// Bounded, synchronous HTTP on URLSession (callers are already on a worker thread). A response larger than
// its cap is cut off and refused, as the Python reference's _read_bounded_http and _stream_to_file do.
import Foundation

struct HTTPError: Error, CustomStringConvertible {
    let description: String
    init(_ d: String) { description = d }
}

final class HTTP: NSObject, URLSessionDataDelegate, URLSessionTaskDelegate {
    /// Tests swap in URLProtocol stubs here.
    static var configuration: URLSessionConfiguration = {
        let c = URLSessionConfiguration.ephemeral
        c.requestCachePolicy = .reloadIgnoringLocalAndRemoteCacheData
        c.urlCache = nil
        return c
    }()

    static var userAgent = "g80-installer-mac"

    private let maxBytes: Int
    private let followRedirects: Bool
    private let sink: FileHandle?
    private var buffer = Data()
    private var received = 0
    private var failure: Error?
    private var response: HTTPURLResponse?
    private var redirectLocation: String?
    private let done = DispatchSemaphore(value: 0)

    private init(maxBytes: Int, followRedirects: Bool, sink: FileHandle?) {
        self.maxBytes = maxBytes
        self.followRedirects = followRedirects
        self.sink = sink
    }

    private func run(_ request: URLRequest) {
        let session = URLSession(configuration: HTTP.configuration, delegate: self, delegateQueue: nil)
        session.dataTask(with: request).resume()
        done.wait()
        session.finishTasksAndInvalidate()
    }

    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive response: URLResponse,
                    completionHandler: @escaping (URLSession.ResponseDisposition) -> Void) {
        self.response = response as? HTTPURLResponse
        if let r = self.response, let cl = r.value(forHTTPHeaderField: "Content-Length"), let n = Int(cl), n > maxBytes {
            failure = HTTPError("response from \(r.url?.absoluteString ?? "?") exceeds \(maxBytes) byte limit (\(n) bytes)")
            completionHandler(.cancel)
            return
        }
        completionHandler(.allow)
    }

    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
        if failure != nil { return }
        received += data.count
        if received > maxBytes {
            failure = HTTPError("response exceeds \(maxBytes) byte limit")
            dataTask.cancel()
            return
        }
        if let s = sink {
            s.write(data)
        } else {
            buffer.append(data)
        }
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                    newRequest request: URLRequest, completionHandler: @escaping (URLRequest?) -> Void) {
        if followRedirects {
            completionHandler(request)
        } else {
            redirectLocation = response.value(forHTTPHeaderField: "Location")
            self.response = response
            completionHandler(nil)
        }
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        if let e = error, failure == nil {
            failure = e
        }
        if response == nil {
            response = task.response as? HTTPURLResponse
        }
        done.signal()
    }

    private static func request(_ url: URL, method: String, timeout: TimeInterval) -> URLRequest {
        var r = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalAndRemoteCacheData, timeoutInterval: timeout)
        r.httpMethod = method
        r.setValue(userAgent, forHTTPHeaderField: "User-Agent")
        return r
    }

    /// GET into memory, at most maxBytes; non-2xx is an error.
    static func get(_ urlString: String, maxBytes: Int, timeout: TimeInterval) throws -> Data {
        guard let url = URL(string: urlString) else {
            throw HTTPError("bad URL \(urlString)")
        }
        let h = HTTP(maxBytes: maxBytes, followRedirects: true, sink: nil)
        h.run(request(url, method: "GET", timeout: timeout))
        if let f = h.failure {
            throw HTTPError("failed to fetch \(urlString): \(f)")
        }
        guard let r = h.response, (200..<300).contains(r.statusCode) else {
            throw HTTPError("failed to fetch \(urlString): HTTP Error \(h.response?.statusCode ?? 0)")
        }
        return h.buffer
    }

    /// GET streamed to a file (created/truncated), at most maxBytes, fsynced.
    static func download(_ urlString: String, to path: String, maxBytes: Int, timeout: TimeInterval) throws {
        guard let url = URL(string: urlString) else {
            throw HTTPError("bad URL \(urlString)")
        }
        try FS.mkdirs(FS.dirname(path))
        FileManager.default.createFile(atPath: path, contents: nil, attributes: nil)
        guard let fh = FileHandle(forWritingAtPath: path) else {
            throw HTTPError("cannot write \(path)")
        }
        let h = HTTP(maxBytes: maxBytes, followRedirects: true, sink: fh)
        h.run(request(url, method: "GET", timeout: timeout))
        fh.synchronizeFile()
        fh.closeFile()
        if let f = h.failure {
            throw HTTPError("failed to download \(urlString): \(f)")
        }
        guard let r = h.response, (200..<300).contains(r.statusCode) else {
            throw HTTPError("failed to download \(urlString): HTTP Error \(h.response?.statusCode ?? 0)")
        }
    }

    /// HEAD without following redirects; returns the Location header of a 3xx (the updater's trick: GitHub's
    /// /releases/latest answers 302 to /releases/tag/<tag>, no API call, no rate limit).
    static func redirectLocation(_ urlString: String, timeout: TimeInterval) -> String? {
        guard let url = URL(string: urlString) else { return nil }
        let h = HTTP(maxBytes: 1 << 20, followRedirects: false, sink: nil)
        h.run(request(url, method: "HEAD", timeout: timeout))
        if let loc = h.redirectLocation {
            return loc
        }
        if let r = h.response, (300..<400).contains(r.statusCode) {
            return r.value(forHTTPHeaderField: "Location")
        }
        return nil
    }
}
