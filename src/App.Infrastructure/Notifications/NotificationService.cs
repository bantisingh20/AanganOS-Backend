using App.Application.Notifications;
using App.Application.Abstractions.Security;
using App.Application.Config;
using App.Application.Messaging;
using App.Application.Notifications;
using App.Domain.Identity;
using App.Domain.Notifications;
using App.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace App.Infrastructure.Notifications;

/// <summary>
/// EF-backed Notification_Service (Req 11, 20.3–20.4, 64.6), Phase 1 Task 7.1 scope: resolve a
/// named template, apply the resident's communication preference, render it for the single intended
/// recipient, and write a <b>transactional outbox</b> row inside the caller's business transaction.
/// It never calls OneSignal — the Task 7.2 worker drains the outbox (Req 11.5).
///
/// <para><b>Transactional outbox.</b> <see cref="EnqueueAsync"/> only <c>Add</c>s the outbox row to
/// the shared request-scoped <see cref="AppDbContext"/>; it does NOT call <c>SaveChanges</c>. The
/// caller's own <c>SaveChanges</c> commits the business change and the outbox row atomically, so a
/// notification is queued only if the originating operation commits and a rollback leaves no stale
/// notification (Req 11.5). Dispatch is therefore always deferred and non-blocking.</para>
///
/// <para><b>Template resolution.</b> Community override wins over the platform default for the same
/// key (same fallback as Config_Service, Req 8.1/8.3). <see cref="NotificationTemplate"/> is a
/// platform-scoped entity, so the tenant global filter does not hide platform defaults; community
/// isolation is enforced here by only ever selecting the community id the caller passed.</para>
///
/// <para><b>Confidentiality (Req 11.3, 64.6).</b> Each request targets exactly one recipient; the
/// outbox row carries that single <see cref="NotificationOutboxMessage.RecipientUserId"/> and the
/// rendered text/payload are scoped to that recipient. No fan-out.</para>
///
/// <para><b>Preferences (Req 20.3, 20.4).</b> A mandatory template (account/security) is always
/// queued. An optional template is queued only if <see cref="ICommunicationPreferences"/> permits
/// the category for the recipient; otherwise a <see cref="OutboxStatus.Suppressed"/> row is written
/// so the decision is auditable and the call returns <see cref="EnqueueOutcome.SuppressedByPreference"/>.</para>
/// </summary>
public sealed class NotificationService(
    AppDbContext db,
    INotificationTemplateRenderer renderer,
    ICommunicationPreferences preferences,
    IMessageSender messages,
    IConfigService config) : INotificationService
{
    private const string EmailLogoUrlKey = "notification.emailLogoUrl";
    private const string DefaultEmailLogoUrl = "https://aanganosapi.sharcnix.com/assets/email-logo.png";

    public async Task<EnqueueOutcome> EnqueueAsync(NotificationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.TemplateKey);

        var template = await ResolveTemplateAsync(request.TemplateKey, request.CommunityId, cancellationToken);
        if (template is null)
        {
            // Misconfiguration, not a user error: do not throw into the business op. The caller
            // gets a non-Queued outcome it can log; the originating operation is unaffected (Req 11.5).
            return EnqueueOutcome.TemplateNotFound;
        }

        // Preference gate: mandatory account/security notices bypass preferences (Req 20.4);
        // optional categories require the resident's opt-in (Req 20.3).
        var mandatory = template.CategoryKind == NotificationCategoryKind.Mandatory;
        var allowed = mandatory || await preferences.IsCategoryAllowedAsync(
            request.RecipientUserId, request.CommunityId, template.Category, cancellationToken);

        var title = renderer.Render(template.TitleTemplate, request.Placeholders);
        var body = renderer.Render(template.BodyTemplate, request.Placeholders);

        var message = new NotificationOutboxMessage
        {
            CommunityId = request.CommunityId,
            TemplateKey = template.Key,
            Category = template.Category,
            CategoryKind = template.CategoryKind,
            Channels = template.Channels,
            RecipientUserId = request.RecipientUserId,
            TargetPlayerId = string.IsNullOrWhiteSpace(request.TargetPlayerId) ? null : request.TargetPlayerId,
            Title = title,
            Body = body,
            PayloadJson = request.PayloadJson,
            Status = allowed ? OutboxStatus.Pending : OutboxStatus.Suppressed,
            Attempts = 0,
            NextAttemptUtc = null,
        };

        // Transactional outbox: stage the row in the caller's context WITHOUT saving. The business
        // operation's own SaveChanges/transaction commits it atomically (Req 11.5).
        await db.Set<NotificationOutboxMessage>().AddAsync(message, cancellationToken);

        // Bridge to the message outbox for the non-push channels this template targets (Req 64). The
        // enqueue is Add-only (no save) so it commits atomically with the push row above. Suppressed
        // (opted-out optional) notifications don't fan out to email/SMS either.
        if (allowed)
        {
            await FanOutToMessageChannelsAsync(template, request, title, body, cancellationToken);
        }

        return allowed ? EnqueueOutcome.Queued : EnqueueOutcome.SuppressedByPreference;
    }

    private async Task FanOutToMessageChannelsAsync(
        NotificationTemplate template,
        NotificationRequest request,
        string renderedTitle,
        string renderedBody,
        CancellationToken cancellationToken)
    {
        var wantsEmail = template.Channels.HasFlag(NotificationChannel.Email);
        var wantsSms = template.Channels.HasFlag(NotificationChannel.Sms);
        var wantsWhatsApp = template.Channels.HasFlag(NotificationChannel.WhatsApp);
        if (!wantsEmail && !wantsSms && !wantsWhatsApp)
        {
            return;
        }

        var contact = await db.Set<App.Domain.Identity.User>().AsNoTracking()
            .Where(u => u.Id == request.RecipientUserId)
            .Select(u => new { u.Email, u.Phone })
            .FirstOrDefaultAsync(cancellationToken);
        if (contact is null)
        {
            return;
        }

        if (wantsEmail && !string.IsNullOrWhiteSpace(contact.Email))
        {
            var subject = renderer.Render(
                string.IsNullOrWhiteSpace(template.EmailSubjectTemplate) ? template.TitleTemplate : template.EmailSubjectTemplate,
                request.Placeholders);
            var inner = string.IsNullOrWhiteSpace(template.EmailHtmlTemplate)
                ? HtmlEscape(renderedBody)
                : renderer.Render(template.EmailHtmlTemplate, request.Placeholders);
            var html = await WrapInEmailLayoutAsync(inner, request, cancellationToken);
            await messages.QueueEmailAsync(contact.Email!, subject, html, cancellationToken);
        }

        if (wantsSms && !string.IsNullOrWhiteSpace(contact.Phone))
        {
            var sms = string.IsNullOrWhiteSpace(template.SmsTemplate)
                ? renderedBody
                : renderer.Render(template.SmsTemplate, request.Placeholders);
            await messages.QueueSmsAsync(contact.Phone!, sms, cancellationToken);
        }

        if (wantsWhatsApp && !string.IsNullOrWhiteSpace(contact.Phone))
        {
            var wa = string.IsNullOrWhiteSpace(template.SmsTemplate)
                ? renderedBody
                : renderer.Render(template.SmsTemplate, request.Placeholders);
            await messages.QueueWhatsAppAsync(contact.Phone!, wa, cancellationToken);
        }
    }

    private async Task<string> WrapInEmailLayoutAsync(string innerHtml, NotificationRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(innerHtml))
        {
            return string.Empty;
        }

        if (innerHtml.TrimStart().StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) ||
            innerHtml.TrimStart().StartsWith("<html", StringComparison.OrdinalIgnoreCase))
        {
            var logo = await config.GetStringAsync(EmailLogoUrlKey, DefaultEmailLogoUrl, cancellationToken: cancellationToken);
            return innerHtml.Replace("{logoUrl}", logo);
        }

        var layout = await db.Set<NotificationTemplate>().AsNoTracking()
            .Where(t => t.Key == NotificationTemplateKeys.EmailLayout && t.CommunityId == null && t.IsActive)
            .Select(t => t.EmailHtmlTemplate)
            .FirstOrDefaultAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(layout))
        {
            return innerHtml;
        }

        var logoUrl = await config.GetStringAsync(EmailLogoUrlKey, DefaultEmailLogoUrl, cancellationToken: cancellationToken);
        var communityName = request.Placeholders is not null && request.Placeholders.TryGetValue("communityName", out var cn) && !string.IsNullOrWhiteSpace(cn)
            ? cn
            : "your community";
        var shell = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["content"] = innerHtml,
            ["logoUrl"] = logoUrl,
            ["communityName"] = communityName,
        };
        return renderer.Render(layout, shell);
    }

    private static string HtmlEscape(string text) =>
        System.Net.WebUtility.HtmlEncode(text ?? string.Empty).Replace("\n", "<br/>");

    /// <summary>
    /// Resolve the active template for the key: community override → platform default (Req 8.1/8.3
    /// semantics). Reads at most two rows and picks in memory (no N+1); AsNoTracking since the
    /// template is only read, not mutated, here.
    /// </summary>
    private async Task<NotificationTemplate?> ResolveTemplateAsync(string key, Guid communityId, CancellationToken cancellationToken)
    {
        var rows = await db.Set<NotificationTemplate>()
            .AsNoTracking()
            .Where(t => t.Key == key && t.IsActive &&
                        (t.CommunityId == null || t.CommunityId == communityId))
            .ToListAsync(cancellationToken);

        return rows.FirstOrDefault(t => t.CommunityId == communityId)
               ?? rows.FirstOrDefault(t => t.CommunityId == null);
    }
}

/// <summary>
/// Who must act on something raised in a wing (a new resident account, a submitted maintenance
/// payment): EVERY admin of that wing and EVERY organization admin of its society (a wing or a
/// society can have several), plus anyone in the wing whose role grants the given permission.
///
/// <para>Called by anonymous sign-up and by residents, so all reads ignore the data filters (which
/// would otherwise hide admin users from them) and check soft-delete themselves.</para>
/// </summary>
internal static class ApprovalRecipients
{
    public const string CommunityAdminRole = "CommunityAdmin";
    public const string SocietyAdminRole = "SocietyAdmin";

    public static async Task<List<Guid>> ResolveAsync(
        AppDbContext db,
        Guid communityId,
        string? permissionResource,
        PermissionAction permissionAction,
        CancellationToken cancellationToken)
    {
        var organizationId = await db.Communities.AsNoTracking().IgnoreQueryFilters()
            .Where(c => c.Id == communityId)
            .Select(c => (Guid?)c.OrganizationId)
            .FirstOrDefaultAsync(cancellationToken);
        if (organizationId == Guid.Empty)
        {
            organizationId = null;
        }

        var orgCommunityIds = organizationId is { } orgId
            ? await db.Communities.AsNoTracking().IgnoreQueryFilters()
                .Where(c => c.OrganizationId == orgId && !c.IsDeleted)
                .Select(c => c.Id)
                .ToListAsync(cancellationToken)
            : new List<Guid>();

        var activeUsers = db.Users.AsNoTracking().IgnoreQueryFilters()
            .Where(u => !u.IsDeleted && u.Status == UserStatus.Active && u.RoleId != null);

        // All wing admins of this wing + all organization admins of this society.
        var adminIds = await (
            from u in activeUsers
            join r in db.Roles.AsNoTracking().IgnoreQueryFilters() on u.RoleId!.Value equals r.Id
            where ((r.Name == CommunityAdminRole || r.Name == SocietyAdminRole) && u.CommunityId == communityId)
               || (r.Name == CurrentUser.OrganizationAdminRole
                   && ((organizationId != null && u.OrganizationId == organizationId)
                       || (u.CommunityId != null && orgCommunityIds.Contains(u.CommunityId.Value))))
            select u.Id)
            .Distinct()
            .ToListAsync(cancellationToken);

        if (string.IsNullOrEmpty(permissionResource))
        {
            return adminIds;
        }

        // Anyone else in the wing whose role is allowed to act on it (e.g. a treasurer).
        var permittedIds = await (
            from u in activeUsers
            where u.CommunityId == communityId
            join rp in db.RolePermissions.AsNoTracking().IgnoreQueryFilters() on u.RoleId!.Value equals rp.RoleId
            join p in db.Permissions.AsNoTracking().IgnoreQueryFilters() on rp.PermissionId equals p.Id
            where p.ResourceType == permissionResource && p.Action == permissionAction
            select u.Id)
            .Distinct()
            .ToListAsync(cancellationToken);

        return adminIds.Union(permittedIds).ToList();
    }

    /// <summary>Push/inbox payload that tells the apps which screen lets the admin act on it.</summary>
    public static string ActionPayload(string type, Guid id, Guid communityId) =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["type"] = type,
            ["id"] = id.ToString(),
            ["communityId"] = communityId.ToString(),
        });
}
