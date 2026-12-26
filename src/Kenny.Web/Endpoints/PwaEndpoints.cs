using System.Security.Cryptography;
using System.Text;

namespace Kenny.Web.Endpoints;

/// <summary>Serves the versioned PWA worker without allowing it or its cache to observe private responses.</summary>
public static class PwaEndpoints
{
    public static void MapPwaEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/service-worker.js", (HttpContext context, BuildInformation build) =>
        {
            context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
            context.Response.Headers["Service-Worker-Allowed"] = "/";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.Text(ServiceWorker(CacheVersion(build)), "text/javascript; charset=utf-8");
        }).AllowAnonymous();
    }

    static string CacheVersion(BuildInformation build)
    {
        var identity = build.Commit ?? build.BuiltAt?.ToString("O") ?? "development";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        return Convert.ToHexString(hash.AsSpan(0, 6));
    }

    static string ServiceWorker(string cacheVersion) => $$"""
        const CACHE_PREFIX = "kenny-pwa-shell-";
        const CACHE_NAME = CACHE_PREFIX + "{{cacheVersion}}";
        const OFFLINE_URL = "/offline.html";
        const STATIC_ASSETS = [
          "/offline.html",
          "/img/pwa-192.png",
          "/img/pwa-512.png",
          "/img/pwa-maskable-512.png"
        ];
        const STATIC_SET = new Set(STATIC_ASSETS);

        self.addEventListener("install", (event) => {
          event.waitUntil((async () => {
            const cache = await caches.open(CACHE_NAME);
            await Promise.all(STATIC_ASSETS.map(async (path) => {
              const response = await fetch(new Request(path, { cache: "reload" }));
              if (!response.ok) {
                throw new Error(`Failed to cache public PWA asset: ${response.status}`);
              }
              await cache.put(path, response);
            }));
          })());
        });

        self.addEventListener("activate", (event) => {
          event.waitUntil((async () => {
            const names = await caches.keys();
            await Promise.all(names
              .filter((name) => name.startsWith(CACHE_PREFIX) && name !== CACHE_NAME)
              .map((name) => caches.delete(name)));
            await self.clients.claim();
          })());
        });

        self.addEventListener("fetch", (event) => {
          const request = event.request;
          const url = new URL(request.url);

          if (request.method !== "GET" || url.origin !== self.location.origin) {
            return;
          }

          if (STATIC_SET.has(url.pathname)) {
            event.respondWith(caches.match(url.pathname).then((cached) => cached || fetch(request)));
            return;
          }

          if (request.mode === "navigate") {
            event.respondWith((async () => {
              try {
                const response = await fetch(request);
                if (response.status === 502 || response.status === 503 || response.status === 504) {
                  return await caches.match(OFFLINE_URL) || response;
                }
                return response;
              } catch {
                return await caches.match(OFFLINE_URL) || Response.error();
              }
            })());
          }
        });
        """;
}
