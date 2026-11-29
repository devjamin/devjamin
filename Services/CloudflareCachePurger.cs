/*
    CloudflareCachePurger.cs, empties Cloudflare's cache for devjamin.com after
    content changes, so visitors see a published or edited article right away
    instead of the page Cloudflare cached before.

    CachePurgeInterceptor calls Request() after every database save that
    touches public content. Requests within a few seconds of each other are
    merged into one purge. Needs CF_ZONE_ID and CF_API_TOKEN (a token with
    Zone > Cache Purge > Purge for devjamin.com); without them it does nothing.
*/
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using devjamin.Models;

namespace devjamin.Services
{
    public class CloudflareCachePurger(IHttpClientFactory httpClientFactory, IConfiguration configuration, ILogger<CloudflareCachePurger> logger)
    {
        private static readonly TimeSpan Delay = TimeSpan.FromSeconds(3);
        private readonly string? _zoneId = configuration["CF_ZONE_ID"];
        private readonly string? _apiToken = configuration["CF_API_TOKEN"];
        private int _pending;

        public bool IsConfigured => !string.IsNullOrWhiteSpace(_zoneId) && !string.IsNullOrWhiteSpace(_apiToken);

        public void Request(string reason)
        {
            if (!IsConfigured)
            {
                return;
            }
            // One purge already waiting covers this change too.
            if (Interlocked.Exchange(ref _pending, 1) == 1)
            {
                return;
            }
            _ = Task.Run(async () =>
            {
                await Task.Delay(Delay);
                Interlocked.Exchange(ref _pending, 0);
                await PurgeAsync(reason);
            });
        }

        private async Task PurgeAsync(string reason)
        {
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, $"https://api.cloudflare.com/client/v4/zones/{_zoneId}/purge_cache")
                    {
                        Content = new StringContent("{\"purge_everything\":true}", Encoding.UTF8, "application/json")
                    };
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiToken);
                    using var response = await httpClientFactory.CreateClient().SendAsync(request);
                    if (response.IsSuccessStatusCode)
                    {
                        logger.LogInformation("Cloudflare cache purged ({Reason})", reason);
                        return;
                    }
                    logger.LogWarning("Cloudflare cache purge failed with {Status} (attempt {Attempt})", (int)response.StatusCode, attempt);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Cloudflare cache purge failed (attempt {Attempt})", attempt);
                }
                await Task.Delay(TimeSpan.FromSeconds(5));
            }
            logger.LogError("Cloudflare cache NOT purged after a content change ({Reason}); purge by hand in the Cloudflare dashboard", reason);
        }
    }

    // Watches every save. A change to a published article (or one that was
    // published before the change), a tag, a media item or an article's tags
    // asks for a purge once the save has succeeded. Drafts and unpublished
    // articles are not on the public site, so they don't.
    public class CachePurgeInterceptor(CloudflareCachePurger purger) : SaveChangesInterceptor
    {
        private static readonly ConditionalWeakTable<DbContext, string> Pending = new();

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Remember(eventData.Context);
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            Remember(eventData.Context);
            return base.SavingChanges(eventData, result);
        }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            Fire(eventData.Context);
            return base.SavedChangesAsync(eventData, result, cancellationToken);
        }

        public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
        {
            Fire(eventData.Context);
            return base.SavedChanges(eventData, result);
        }

        private static void Remember(DbContext? context)
        {
            if (context == null)
            {
                return;
            }
            var reason = PublicChange(context.ChangeTracker.Entries());
            if (reason != null)
            {
                Pending.AddOrUpdate(context, reason);
            }
        }

        private void Fire(DbContext? context)
        {
            if (context != null && Pending.TryGetValue(context, out var reason))
            {
                Pending.Remove(context);
                purger.Request(reason);
            }
        }

        private static string? PublicChange(IEnumerable<EntityEntry> entries)
        {
            foreach (var entry in entries)
            {
                if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
                {
                    continue;
                }
                switch (entry.Entity)
                {
                    case BlogPost post:
                        var wasPublished = entry.State != EntityState.Added && (bool)entry.Property(nameof(BlogPost.IsPublished)).OriginalValue!;
                        if (post.IsPublished || wasPublished)
                        {
                            return $"article {post.BlogPostId} {entry.State.ToString().ToLowerInvariant()}";
                        }
                        break;
                    case BlogTag:
                        return "tag changed";
                    case BlogMedia:
                        return "media changed";
                    case BlogPostSlugHistory:
                        return "slug changed";
                    case Dictionary<string, object>:
                        return "article tags changed"; // the BlogPostTags join table
                }
            }
            return null;
        }
    }
}
