// Bounded, synchronous HTTP on HttpWebRequest (callers are on a worker thread). A response larger than its
// cap is cut off and refused, as the reference's _read_bounded_http and _stream_to_file do (mac: HTTP.swift).
using System;
using System.IO;
using System.Net;

namespace G80Apps
{
    public sealed class HttpException : G80Exception
    {
        public HttpException(string m) : base(m) { }
    }

    public static class Http
    {
        public static string UserAgent = "g80-installer-windows";

        static Http()
        {
            try
            {
                // .NET 4.8 lets Windows pick (SystemDefault = 0, TLS 1.2 and 1.3); anything older gets TLS 1.2 added
                if ((int)ServicePointManager.SecurityProtocol != 0)
                    ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
            }
            catch (Exception) { }
        }

        static HttpWebRequest Request(string url, string method, int timeoutMs, bool follow)
        {
            HttpWebRequest r;
            try { r = (HttpWebRequest)WebRequest.Create(url); }
            catch (Exception) { throw new HttpException("bad URL " + url); }
            r.Method = method;
            r.AllowAutoRedirect = follow;
            r.UserAgent = UserAgent;
            r.Timeout = timeoutMs;
            r.ReadWriteTimeout = timeoutMs;
            r.CachePolicy = new System.Net.Cache.RequestCachePolicy(System.Net.Cache.RequestCacheLevel.NoCacheNoStore);
            if (r.RequestUri.IsLoopback) r.Proxy = null;  // the tests' stand-in GitHub, never through a proxy
            return r;
        }

        static void Copy(HttpWebResponse resp, Stream sink, long maxBytes, string url)
        {
            if (resp.ContentLength > maxBytes)
                throw new HttpException("response from " + url + " exceeds " + maxBytes + " byte limit (" + resp.ContentLength + " bytes)");
            byte[] buf = new byte[65536];
            long total = 0;
            using (Stream s = resp.GetResponseStream())
            {
                int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    total += n;
                    if (total > maxBytes) throw new HttpException("response exceeds " + maxBytes + " byte limit");
                    sink.Write(buf, 0, n);
                }
            }
        }

        static string Describe(WebException e)
        {
            HttpWebResponse r = e.Response as HttpWebResponse;
            if (r != null) return "HTTP Error " + (int)r.StatusCode;
            return e.Message;
        }

        /// <summary>GET into memory, at most maxBytes; non-2xx is an error.</summary>
        public static byte[] Get(string url, long maxBytes, int timeoutMs)
        {
            try
            {
                using (HttpWebResponse resp = (HttpWebResponse)Request(url, "GET", timeoutMs, true).GetResponse())
                using (MemoryStream m = new MemoryStream())
                {
                    int code = (int)resp.StatusCode;
                    if (code < 200 || code >= 300) throw new HttpException("failed to fetch " + url + ": HTTP Error " + code);
                    Copy(resp, m, maxBytes, url);
                    return m.ToArray();
                }
            }
            catch (WebException e)
            {
                throw new HttpException("failed to fetch " + url + ": " + Describe(e));
            }
            catch (HttpException e)
            {
                if (e.Message.StartsWith("failed to fetch")) throw;
                throw new HttpException("failed to fetch " + url + ": " + e.Message);
            }
            catch (IOException e)
            {
                throw new HttpException("failed to fetch " + url + ": " + e.Message);
            }
        }

        /// <summary>GET streamed to a file (created or truncated), at most maxBytes, flushed to the disk.</summary>
        public static void Download(string url, string path, long maxBytes, int timeoutMs)
        {
            FS.Mkdirs(FS.DirName(path));
            try
            {
                using (HttpWebResponse resp = (HttpWebResponse)Request(url, "GET", timeoutMs, true).GetResponse())
                {
                    int code = (int)resp.StatusCode;
                    if (code < 200 || code >= 300) throw new HttpException("failed to download " + url + ": HTTP Error " + code);
                    using (FileStream f = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                    {
                        Copy(resp, f, maxBytes, url);
                        f.Flush(true);
                    }
                }
            }
            catch (WebException e)
            {
                throw new HttpException("failed to download " + url + ": " + Describe(e));
            }
            catch (HttpException e)
            {
                if (e.Message.StartsWith("failed to download")) throw;
                throw new HttpException("failed to download " + url + ": " + e.Message);
            }
            catch (IOException e)
            {
                throw new HttpException("failed to download " + url + ": " + e.Message);
            }
        }

        /// <summary>HEAD without following redirects; the Location of a 3xx (the updater's trick: GitHub's
        /// /releases/latest answers 302 to /releases/tag/vX.Y.Z, no API call, no rate limit).</summary>
        public static string RedirectLocation(string url, int timeoutMs)
        {
            try
            {
                using (HttpWebResponse resp = (HttpWebResponse)Request(url, "HEAD", timeoutMs, false).GetResponse())
                {
                    int code = (int)resp.StatusCode;
                    return code >= 300 && code < 400 ? resp.Headers["Location"] : null;
                }
            }
            catch (WebException e)
            {
                HttpWebResponse r = e.Response as HttpWebResponse;
                if (r != null)
                {
                    try
                    {
                        int code = (int)r.StatusCode;
                        if (code >= 300 && code < 400) return r.Headers["Location"];
                    }
                    finally
                    {
                        r.Close();
                    }
                }
                return null;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
