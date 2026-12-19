using System.Globalization;
using System.Net;
using MembersGuild.API.Extensions;
using MembersGuild.Data.Contexts;
using MembersGuild.Data.Models.Club;
using Microsoft.EntityFrameworkCore;
using System.Text;

namespace MembersGuild.API.Services;

public record ClubBrand(string Slug, string Name, string? LogoUrl, string PrimaryColor);

public record ShopNotificationSettings(
    bool SalesReportEnabled, string SalesReportRecipients,
    bool DepositAlertEnabled, string DepositAlertRecipients,
    bool PickingSlipEnabled, string PickingSlipRecipients);

public class ShopNotificationService
{
    // ⚠ SET THIS: the staff page where orders are viewed/confirmed (path only, no domain)
    private const string OrdersPagePath = "/management/orders";

    private const int DepositDelayMinutes = 10;  // wait before announcing a still-unpaid order
    private const int LookbackHours = 24;        // never announce orders older than this

    private readonly ClubDbContextFactory _dbFactory;
    private readonly EmailService _email;
    private readonly ILogger<ShopNotificationService> _log;

    public ShopNotificationService(
        ClubDbContextFactory dbFactory, EmailService email, ILogger<ShopNotificationService> log)
    {
        _dbFactory = dbFactory;
        _email = email;
        _log = log;
    }

    // ── Settings ──────────────────────────────────────────────────────────────

    private sealed record NotifySettings(
        bool DepositOn, List<string> DepositTo,
        bool PickingOn, List<string> PickingTo,
        string Timezone);

    private static readonly string[] SettingKeys =
    {
        "notify_deposit_alert_enabled", "notify_deposit_alert_recipients",
        "notify_picking_slip_enabled", "notify_picking_slip_recipients",
        "club_timezone",
    };

    private static async Task<NotifySettings> LoadSettingsAsync(ClubDbContext db)
    {
        var s = await db.ClubSettings.AsNoTracking()
            .Where(x => SettingKeys.Contains(x.Key))
            .ToDictionaryAsync(x => x.Key, x => x.Value);
        string Get(string k, string d) => s.TryGetValue(k, out var v) && v != null ? v : d;

        return new NotifySettings(
            Get("notify_deposit_alert_enabled", "false") == "true",
            ParseRecipients(Get("notify_deposit_alert_recipients", "")),
            Get("notify_picking_slip_enabled", "false") == "true",
            ParseRecipients(Get("notify_picking_slip_recipients", "")),
            Get("club_timezone", "Australia/Brisbane"));
    }

    private static readonly char[] Separators = { ',', ';', '\n', '\r', ' ', '\t' };

    public static List<string> SplitAddresses(string? raw) =>
        (raw ?? "").Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    public static bool LooksLikeEmail(string s)
    {
        var at = s.IndexOf('@');
        return at > 0 && at == s.LastIndexOf('@') && s.IndexOf('.', at) > at + 1 && s[^1] != '.';
    }

    public static List<string> ParseRecipients(string? raw) =>
        SplitAddresses(raw).Where(LooksLikeEmail).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    // ── Entry points ──────────────────────────────────────────────────────────

    /// <summary>Called straight after a successful card payment (request path).</summary>
    public async Task OnCardPaymentConfirmedAsync(int orderId, ClubBrand brand)
    {
        try
        {
            await using var db = _dbFactory.CreateForCurrentClub();
            var settings = await LoadSettingsAsync(db);
            if (!settings.DepositOn && !settings.PickingOn) return;

            var order = default(ShopOrder);
            if (await ClaimAsync(db, orderId))
            {
                order = await LoadOrderAsync(db, orderId);
                if (order is not null) await SendForOrderAsync(db, brand, settings, order);
            }
            else
            {
                // Already announced as unpaid (member left, then came back and paid by card)
                order = await LoadOrderAsync(db, orderId);
                if (order is not null) await SendPaidUpdateAsync(brand, settings, order);
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Shop notification failed for order {OrderId}", orderId);
        }
    }

    /// <summary>Called by the background worker for each club: announces orders still unpaid after the delay.</summary>
    public async Task SweepAsync(ClubDbContext db, ClubBrand brand)
    {
        var settings = await LoadSettingsAsync(db);
        if (!settings.DepositOn && !settings.PickingOn) return;

        var now = DateTime.UtcNow;
        var cutoff = now.AddMinutes(-DepositDelayMinutes);
        var earliest = now.AddHours(-LookbackHours);

        var ids = await db.ShopOrders.AsNoTracking()
            .Where(o => o.Status == "pending" && o.NotifiedAt == null
                     && o.CreatedAt <= cutoff && o.CreatedAt >= earliest)
            .OrderBy(o => o.CreatedAt)
            .Select(o => o.Id)
            .ToListAsync();

        foreach (var id in ids)
        {
            try
            {
                if (!await ClaimAsync(db, id)) continue;
                var order = await LoadOrderAsync(db, id);
                if (order is not null) await SendForOrderAsync(db, brand, settings, order);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Shop notification failed for order {OrderId}", id);
            }
        }
    }

    // ── Core ──────────────────────────────────────────────────────────────────

    // Atomically marks the order as announced. Only one caller can win, so nothing sends twice.
    private static async Task<bool> ClaimAsync(ClubDbContext db, int orderId)
    {
        var rows = await db.ShopOrders
            .Where(o => o.Id == orderId && o.NotifiedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.NotifiedAt, (DateTime?)DateTime.UtcNow));
        return rows == 1;
    }

    private static Task<ShopOrder?> LoadOrderAsync(ClubDbContext db, int id) =>
        db.ShopOrders.AsNoTracking()
            .Include(o => o.User)
            .Include(o => o.Items).ThenInclude(i => i.ShopItem)
            .FirstOrDefaultAsync(o => o.Id == id);

    private async Task SendForOrderAsync(ClubDbContext db, ClubBrand brand, NotifySettings s, ShopOrder order)
    {
        if (order.Status == "cancelled") return;

        var paid = order.Status != "pending";
        var hasCredits = order.Items.Any(IsCreditLine);
        var merch = order.Items.Where(i => !IsCreditLine(i)).ToList();
        var tz = ResolveZone(s.Timezone);

        if (!paid && hasCredits && s.DepositOn && s.DepositTo.Count > 0)
        {
            var since = DateTime.UtcNow.AddDays(-30);
            var others = await db.ShopOrders.AsNoTracking()
                .Include(o => o.User)
                .Where(o => o.Id != order.Id && o.Status == "pending"
                         && o.PaymentMethod == "bank_transfer" && o.TotalCredits > 0
                         && o.CreatedAt >= since)
                .OrderBy(o => o.CreatedAt)
                .ToListAsync();
            await SendDepositAlertAsync(brand, s.DepositTo, order, merch.Count > 0, others, tz, "");
        }

        if (merch.Count > 0 && s.PickingOn && s.PickingTo.Count > 0)
            await SendPickingSlipAsync(brand, s.PickingTo, order, merch, paid, tz, "");
    }

    private async Task SendPaidUpdateAsync(ClubBrand brand, NotifySettings s, ShopOrder order)
    {
        var to = new List<string>();
        if (s.DepositOn) to.AddRange(s.DepositTo);
        if (s.PickingOn) to.AddRange(s.PickingTo);
        to = to.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (to.Count == 0) return;

        var content = $@"
            <h2 style='color:#111827;margin-top:0;'>Payment update</h2>
            <p style='color:#374151;'><strong>{Enc(MemberName(order))}</strong> has now paid order
               <strong style='font-family:monospace;'>{Enc(order.PaymentReference)}</strong>
               ({Money(order.TotalAmount)}) by card.</p>
            <p style='color:#374151;'>No bank deposit is needed for this order, so you can stop watching for it.</p>";

        await _email.SendBrandedAsync(to,
            $"Payment update — {order.PaymentReference} paid by card",
            content, brand.Name, brand.Slug, brand.LogoUrl, brand.PrimaryColor);
    }

    // ── Emails ────────────────────────────────────────────────────────────────

    private async Task SendDepositAlertAsync(
        ClubBrand brand, List<string> to, ShopOrder order, bool hasMerch,
        List<ShopOrder> others, TimeZoneInfo tz, string subjectPrefix)
    {
        var name = MemberName(order);
        var email = order.User?.Email ?? "";
        var creditWord = order.TotalCredits == 1 ? "credit" : "credits";
        var color = brand.PrimaryColor;

        var refHtml = $"<strong style='font-family:monospace;font-size:15px;'>{Enc(order.PaymentReference)}</strong>";
        var memberHtml = $"{Enc(name)} (<a href='mailto:{Enc(email)}' style='color:{color};'>{Enc(email)}</a>)";
        var detailRows =
            DetailRow("Deposit reference", refHtml, true) +
            DetailRow("Amount", $"<strong>{Money(order.TotalAmount)}</strong>", false) +
            DetailRow("Member", memberHtml, true) +
            DetailRow("Ordered", Stamp(order.CreatedAt, tz), false);

        var merchNote = hasMerch
            ? "<p style='color:#6b7280;font-size:13px;'>This order also includes merchandise. A picking slip is sent separately.</p>"
            : "";

        var othersHtml = "";
        if (others.Count > 0)
        {
            var rows = string.Join("", others.Take(10).Select((o, i) =>
            {
                var days = (DateTime.UtcNow - o.CreatedAt).Days;
                var age = days <= 0 ? "today" : days == 1 ? "1 day" : $"{days} days";
                return $"<tr style='{(i % 2 == 0 ? "background:#f9fafb;" : "")}'>" +
                       $"<td style='padding:8px 12px;font-family:monospace;'>{Enc(o.PaymentReference)}</td>" +
                       $"<td style='padding:8px 12px;'>{Enc(MemberName(o))}</td>" +
                       $"<td style='padding:8px 12px;text-align:right;'>{Money(o.TotalAmount)}</td>" +
                       $"<td style='padding:8px 12px;text-align:right;color:#6b7280;'>{age}</td></tr>";
            }));
            var more = others.Count > 10
                ? $"<p style='color:#6b7280;font-size:13px;'>+ {others.Count - 10} more on the orders page</p>"
                : "";
            othersHtml = $@"
                <h3 style='color:#111827;margin:32px 0 8px;'>Also awaiting payment ({others.Count})</h3>
                <table style='width:100%;border-collapse:collapse;font-size:13px;'>
                  <thead><tr style='background:{color};color:#ffffff;'>
                    <th style='padding:8px 12px;text-align:left;'>Reference</th>
                    <th style='padding:8px 12px;text-align:left;'>Member</th>
                    <th style='padding:8px 12px;text-align:right;'>Amount</th>
                    <th style='padding:8px 12px;text-align:right;'>Waiting</th>
                  </tr></thead>
                  <tbody>{rows}</tbody>
                </table>{more}";
        }

        var content = $@"
            <h2 style='color:#111827;margin-top:0;'>Watch for these payments</h2>
            <p style='color:#374151;'><strong>{Enc(name)}</strong> has bought
               <strong>{order.TotalCredits} {creditWord}</strong> and will pay by direct deposit.
               Please keep an eye on the club&#39;s bank account for
               <strong>{Money(order.TotalAmount)}</strong>.</p>
            <table style='width:100%;border-collapse:collapse;font-size:14px;margin:16px 0;'>{detailRows}</table>
            <p style='color:#6b7280;font-size:13px;margin:16px 0 0;'>What they bought</p>
            {ItemList(order.Items)}
            {merchNote}
            <p style='color:#374151;margin-top:20px;'>When the payment clears, open the order and confirm it.
               That releases the credits to the member and moves the order from <em>Pending</em> to complete.</p>
            {EmailService.ActionButton(OrdersUrl(brand, "?status=pending"), "Watch for these payments", color)}
            {othersHtml}";

        await _email.SendBrandedAsync(to,
            $"{subjectPrefix}Watch for payment — {name} · {order.TotalCredits} {creditWord} · {Money(order.TotalAmount)}",
            content, brand.Name, brand.Slug, brand.LogoUrl, color);
    }

    private async Task SendPickingSlipAsync(
        ClubBrand brand, List<string> to, ShopOrder order, List<ShopOrderItem> merch,
        bool paid, TimeZoneInfo tz, string subjectPrefix)
    {
        var name = MemberName(order);
        var email = order.User?.Email ?? "";
        var color = brand.PrimaryColor;
        var paidByCard = paid && order.PaymentMethod == "square";

        var (bannerBg, bannerFg, bannerText) = !paid
            ? ("#fffbeb", "#92400e", "AWAITING PAYMENT. Don&#39;t hand anything over until the deposit has cleared.")
            : paidByCard
                ? ("#ecfdf3", "#166534", "PAID BY CARD. Ready to arrange.")
                : ("#ecfdf3", "#166534", "PAID. Ready to arrange.");

        var itemRows = string.Join("", merch.Select((i, idx) =>
            $"<tr style='{(idx % 2 == 0 ? "background:#f9fafb;" : "")}'>" +
            $"<td style='padding:10px 12px;font-weight:700;width:60px;'>{i.Quantity} ×</td>" +
            $"<td style='padding:10px 12px;'>{Enc(i.ItemNameSnapshot)}</td>" +
            $"<td style='padding:10px 12px;color:#374151;'>{Enc(i.VariantNameSnapshot)}</td></tr>"));

        var detailRows =
            DetailRow("Name", $"<strong>{Enc(name)}</strong>", true) +
            DetailRow("Email", $"<a href='mailto:{Enc(email)}' style='color:{color};'>{Enc(email)}</a>", false) +
            DetailRow("Order", $"<span style='font-family:monospace;'>{Enc(order.PaymentReference)}</span>", true) +
            DetailRow("Ordered", Stamp(order.CreatedAt, tz), false);

        var content = $@"
            <h2 style='color:#111827;margin-top:0;'>Picking slip</h2>
            <div style='background:{bannerBg};color:{bannerFg};padding:12px 16px;border-radius:8px;
                        font-weight:600;font-size:14px;margin-bottom:20px;'>{bannerText}</div>
            <table style='width:100%;border-collapse:collapse;font-size:14px;margin-bottom:24px;'>{detailRows}</table>
            <table style='width:100%;border-collapse:collapse;font-size:15px;'>
              <thead><tr style='background:{color};color:#ffffff;'>
                <th style='padding:10px 12px;text-align:left;'>Qty</th>
                <th style='padding:10px 12px;text-align:left;'>Item</th>
                <th style='padding:10px 12px;text-align:left;'>Size / variant</th>
              </tr></thead>
              <tbody>{itemRows}</tbody>
            </table>
            <p style='color:#6b7280;font-size:13px;margin-top:20px;'>
               Arrange the handover with the member using their email above, then mark the order as delivered in the portal.</p>
            {EmailService.ActionButton(OrdersUrl(brand), "Open orders", color)}";

        await _email.SendBrandedAsync(to,
            $"{subjectPrefix}Picking slip — {name} ({order.PaymentReference}){(paid ? "" : " · awaiting payment")}",
            content, brand.Name, brand.Slug, brand.LogoUrl, color);
    }

    // ── Test send (Settings → "Send me a test email") ─────────────────────────

    public async Task SendTestAsync(string kind, string toEmail, ClubBrand brand)
    {
        await using var db = _dbFactory.CreateForCurrentClub();
        var tz = ResolveZone((await LoadSettingsAsync(db)).Timezone);
        var to = new List<string> { toEmail };

                if (kind == "sales")
        {
            await SendWeeklyReportAsync(db, brand, to, tz, LastReportWeek(tz, DateTime.UtcNow), "[TEST] ");
            return;
        }

        var sampleUser = new User { FirstName = "Sample", LastName = "Member", Email = "sample.member@example.com" };
        var order = new ShopOrder
        {
            User = sampleUser,
            PaymentReference = $"{brand.Slug.ToUpper()}-MEMBER-0",
            Status = "pending",
            PaymentMethod = "bank_transfer",
            TotalAmount = 55m,
            TotalCredits = 10,
            CreatedAt = DateTime.UtcNow,
            Items = new List<ShopOrderItem>
            {
                new() { ItemNameSnapshot = "10 Credit Pack", Quantity = 1, UnitPrice = 50m, CreditValue = 10,
                        ShopItem = new ShopItem { Category = "credits" } },
                new() { ItemNameSnapshot = "Club Cap", VariantNameSnapshot = "Navy", Quantity = 1, UnitPrice = 5m,
                        ShopItem = new ShopItem { Category = "merchandise" } },
            },
        };
        var merch = order.Items.Where(i => !IsCreditLine(i)).ToList();

        if (kind == "deposit")
        {
            var sampleOther = new ShopOrder
            {
                User = new User { FirstName = "Another", LastName = "Member", Email = "another@example.com" },
                PaymentReference = $"{brand.Slug.ToUpper()}-ANOTHER-0",
                TotalAmount = 25m,
                CreatedAt = DateTime.UtcNow.AddDays(-2),
            };
            await SendDepositAlertAsync(brand, to, order, true, new List<ShopOrder> { sampleOther }, tz, "[TEST] ");
        }
        else
        {
            await SendPickingSlipAsync(brand, to, order, merch, false, tz, "[TEST] ");
        }
    }

        // ── Weekly sales report ───────────────────────────────────────────────────

    private sealed record SalesSettings(bool On, List<string> To, string LastWeek, string Timezone);
    private sealed record ReportWeek(DateTime StartUtc, DateTime EndUtc, DateTime StartLocal);

    private static async Task<SalesSettings> LoadSalesSettingsAsync(ClubDbContext db)
    {
        var keys = new[]
        {
            "notify_sales_report_enabled", "notify_sales_report_recipients",
            "notify_sales_report_last_week", "club_timezone",
        };
        var s = await db.ClubSettings.AsNoTracking()
            .Where(x => keys.Contains(x.Key))
            .ToDictionaryAsync(x => x.Key, x => x.Value);
        string Get(string k, string d) => s.TryGetValue(k, out var v) && v != null ? v : d;

        return new SalesSettings(
            Get("notify_sales_report_enabled", "false") == "true",
            ParseRecipients(Get("notify_sales_report_recipients", "")),
            Get("notify_sales_report_last_week", ""),
            Get("club_timezone", "Australia/Brisbane"));
    }

    private static async Task SaveSettingAsync(ClubDbContext db, string key, string value)
    {
        var row = await db.ClubSettings.FirstOrDefaultAsync(x => x.Key == key);
        if (row is null) db.ClubSettings.Add(new ClubSetting { Key = key, Value = value });
        else row.Value = value;
        await db.SaveChangesAsync();
    }

    // The Mon–Sun week most recently completed. The week "rolls over" at 7:00am Monday club time,
    // so last week's report becomes due at 7am, not at midnight.
    private static ReportWeek LastReportWeek(TimeZoneInfo tz, DateTime nowUtc)
    {
        var anchor = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, tz).AddHours(-7);
        var thisMonday = anchor.Date.AddDays(-(((int)anchor.DayOfWeek + 6) % 7));
        var lastMonday = thisMonday.AddDays(-7);
        return new ReportWeek(LocalToUtc(lastMonday, tz), LocalToUtc(thisMonday, tz), lastMonday);
    }

    private static DateTime LocalToUtc(DateTime local, TimeZoneInfo tz) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), tz);

    private static DateTime ToLocal(DateTime utc, TimeZoneInfo tz) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), tz);

    /// <summary>Worker calls this every cycle. Sends at most once per week.</summary>
    public async Task SendWeeklyReportIfDueAsync(ClubDbContext db, ClubBrand brand)
    {
        var s = await LoadSalesSettingsAsync(db);
        if (!s.On || s.To.Count == 0) return;

        var tz = ResolveZone(s.Timezone);
        var week = LastReportWeek(tz, DateTime.UtcNow);
        var marker = week.StartLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (s.LastWeek == marker) return;

        await SendWeeklyReportAsync(db, brand, s.To, tz, week, "");
        await SaveSettingAsync(db, "notify_sales_report_last_week", marker);
    }

    private async Task SendWeeklyReportAsync(
        ClubDbContext db, ClubBrand brand, List<string> to, TimeZoneInfo tz, ReportWeek week, string subjectPrefix)
    {
        var color = brand.PrimaryColor;

        var orders = await db.ShopOrders.AsNoTracking()
            .Include(o => o.User)
            .Include(o => o.Items).ThenInclude(i => i.ShopItem)
            .Where(o => o.CreatedAt >= week.StartUtc && o.CreatedAt < week.EndUtc && o.Status != "cancelled")
            .OrderBy(o => o.CreatedAt)
            .ToListAsync();

        var since = DateTime.UtcNow.AddDays(-90);
        var outstanding = await db.ShopOrders.AsNoTracking()
            .Include(o => o.User)
            .Where(o => o.Status == "pending" && o.CreatedAt >= since)
            .OrderBy(o => o.CreatedAt)
            .ToListAsync();

        bool IsOnline(ShopOrder o) => o.PaymentMethod == "square";

        var total = orders.Sum(o => o.TotalAmount);
        var online = orders.Where(IsOnline).Sum(o => o.TotalAmount);
        var deposit = total - online;
        var pendingTotal = orders.Where(o => o.Status == "pending").Sum(o => o.TotalAmount);
        var pendingCount = orders.Count(o => o.Status == "pending");
        var creditsSold = orders.Sum(o => o.TotalCredits);
        var creditsRevenue = orders.SelectMany(o => o.Items).Where(IsCreditLine).Sum(i => i.UnitPrice * i.Quantity);
        var merchRevenue = orders.SelectMany(o => o.Items).Where(i => !IsCreditLine(i)).Sum(i => i.UnitPrice * i.Quantity);

        var first = week.StartLocal;
        var last = week.StartLocal.AddDays(6);
        var range = $"{first.ToString("d MMM", CultureInfo.InvariantCulture)} – {last.ToString("d MMM yyyy", CultureInfo.InvariantCulture)}";

        string Stat(string value, string label, string colour, bool border) =>
            $"<td style='padding:16px 8px;{(border ? "border-left:1px solid #e5e7eb;" : "")}'>" +
            $"<div style='font-size:22px;font-weight:700;color:{colour};'>{value}</div>" +
            $"<div style='font-size:11px;color:#6b7280;text-transform:uppercase;letter-spacing:0.05em;margin-top:4px;'>{label}</div></td>";

        var stats =
            Stat(Money(total), "Total sales", "#111827", false) +
            Stat(orders.Count.ToString(CultureInfo.InvariantCulture), "Orders", "#111827", true) +
            Stat(Money(online), "Online", "#16a34a", true) +
            Stat(Money(deposit), "Deposit", "#2563eb", true);

        var breakdown =
            DetailRow("Credits sold", $"{creditsSold} credits · {Money(creditsRevenue)}", true) +
            DetailRow("Merchandise", Money(merchRevenue), false) +
            DetailRow("Paid", Money(total - pendingTotal), true) +
            DetailRow("Awaiting payment", $"{pendingCount} {(pendingCount == 1 ? "order" : "orders")} · {Money(pendingTotal)}", false);

        var emptyNote = orders.Count == 0
            ? "<p style='color:#6b7280;'>No orders were placed this week.</p>"
            : "";

        var content = $@"
            <h2 style='color:#111827;margin-top:0;'>Weekly Sales Report</h2>
            <p style='color:#6b7280;margin-top:-8px;'>{range}</p>
            {emptyNote}
            <table style='width:100%;border-collapse:collapse;text-align:center;margin:20px 0;background:#f9fafb;border-radius:8px;overflow:hidden;'>
              <tr>{stats}</tr>
            </table>
            <table style='width:100%;border-collapse:collapse;font-size:14px;'>{breakdown}</table>
            <p style='color:#6b7280;font-size:13px;margin-top:20px;'>
               Every order from the week is in the attached CSV (date, member, items, amount, method and status).
               Cancelled orders are not included.</p>
            {OutstandingTable(outstanding, color)}
            {EmailService.ActionButton(OrdersUrl(brand), "Open orders", color)}";

        // CSV (UTF-8 with BOM so Excel shows characters correctly)
        var csv = new StringBuilder();
        csv.AppendLine("Date,Reference,Member,Email,Items,Credits,Amount,Method,Status");
        foreach (var o in orders)
        {
            var items = string.Join("; ", o.Items.Select(i =>
                $"{i.Quantity} x {i.ItemNameSnapshot}" +
                (string.IsNullOrEmpty(i.VariantNameSnapshot) ? "" : $" ({i.VariantNameSnapshot})")));
            csv.AppendLine(string.Join(",", new[]
            {
                Csv(ToLocal(o.CreatedAt, tz).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)),
                Csv(o.PaymentReference),
                Csv(MemberName(o)),
                Csv(o.User?.Email),
                Csv(items),
                o.TotalCredits.ToString(CultureInfo.InvariantCulture),
                o.TotalAmount.ToString("0.00", CultureInfo.InvariantCulture),
                Csv(IsOnline(o) ? "Online" : "Deposit"),
                Csv(StatusLabel(o.Status)),
            }));
        }
        var bytes = new UTF8Encoding(true).GetPreamble()
            .Concat(Encoding.UTF8.GetBytes(csv.ToString())).ToArray();
        var fileName = $"sales-{first.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}-to-{last.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.csv";

        await _email.SendBrandedWithAttachmentAsync(to,
            $"{subjectPrefix}Weekly sales report — {range} · {Money(total)} ({orders.Count} {(orders.Count == 1 ? "order" : "orders")})",
            content, brand.Name, brand.Slug, brand.LogoUrl, color, fileName, bytes);
    }

    private static string OutstandingTable(List<ShopOrder> pending, string color)
    {
        if (pending.Count == 0) return "";
        var rows = string.Join("", pending.Take(15).Select((o, i) =>
        {
            var days = (DateTime.UtcNow - o.CreatedAt).Days;
            var age = days <= 0 ? "today" : days == 1 ? "1 day" : $"{days} days";
            return $"<tr style='{(i % 2 == 0 ? "background:#f9fafb;" : "")}'>" +
                   $"<td style='padding:8px 12px;font-family:monospace;'>{Enc(o.PaymentReference)}</td>" +
                   $"<td style='padding:8px 12px;'>{Enc(MemberName(o))}</td>" +
                   $"<td style='padding:8px 12px;text-align:right;'>{Money(o.TotalAmount)}</td>" +
                   $"<td style='padding:8px 12px;text-align:right;color:#6b7280;'>{age}</td></tr>";
        }));
        var more = pending.Count > 15
            ? $"<p style='color:#6b7280;font-size:13px;'>+ {pending.Count - 15} more on the orders page</p>"
            : "";
        return $@"
            <h3 style='color:#111827;margin:28px 0 8px;'>Outstanding payments ({pending.Count} · {Money(pending.Sum(o => o.TotalAmount))})</h3>
            <table style='width:100%;border-collapse:collapse;font-size:13px;'>
              <thead><tr style='background:{color};color:#ffffff;'>
                <th style='padding:8px 12px;text-align:left;'>Reference</th>
                <th style='padding:8px 12px;text-align:left;'>Member</th>
                <th style='padding:8px 12px;text-align:right;'>Amount</th>
                <th style='padding:8px 12px;text-align:right;'>Waiting</th>
              </tr></thead>
              <tbody>{rows}</tbody>
            </table>{more}";
    }

    private static string StatusLabel(string status) => status switch
    {
        "pending" => "Pending payment",
        "payment_confirmed" => "Paid",
        "pending_delivery" => "Paid, to collect",
        "delivered" => "Complete",
        "cancelled" => "Cancelled",
        _ => status,
    };

    private static string Csv(string? v)
    {
        var s = v ?? "";
        if (s.Length > 0 && "=+-@".IndexOf(s[0]) >= 0) s = "'" + s;   // stop spreadsheet formula injection
        return "\"" + s.Replace("\"", "\"\"") + "\"";
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static string Enc(string? s) => WebUtility.HtmlEncode(s ?? "");
    private static string Money(decimal v) => $"${v:N2}";
    private static string MemberName(ShopOrder o) => $"{o.User?.FirstName} {o.User?.LastName}".Trim();

    private static TimeZoneInfo ResolveZone(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch { return TimeZoneInfo.Utc; }
    }

    private static string Stamp(DateTime utc, TimeZoneInfo tz) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), tz)
            .ToString("ddd d MMM yyyy, h:mm tt", CultureInfo.InvariantCulture);

    private static string OrdersUrl(ClubBrand b, string query = "") =>
        $"https://{b.Slug}.membersguild.com.au{OrdersPagePath}{query}";

    private static string DetailRow(string label, string valueHtml, bool shade) =>
        $"<tr style='{(shade ? "background:#f9fafb;" : "")}'>" +
        $"<td style='padding:10px 12px;color:#6b7280;width:130px;'>{label}</td>" +
        $"<td style='padding:10px 12px;'>{valueHtml}</td></tr>";

    private static string ItemList(IEnumerable<ShopOrderItem> items) =>
        "<ul style='margin:8px 0 0;padding-left:20px;color:#374151;'>" +
        string.Join("", items.Select(i =>
            $"<li style='margin:4px 0;'>{i.Quantity} × {Enc(i.ItemNameSnapshot)}" +
            (string.IsNullOrEmpty(i.VariantNameSnapshot) ? "" : $" — {Enc(i.VariantNameSnapshot)}") +
            "</li>")) +
        "</ul>";

        // A line is a credit purchase if it grants credits. This is the same rule payment confirmation uses.
    private static bool IsCreditLine(ShopOrderItem i) =>
        i.CreditValue > 0 || i.ShopItem?.Category == "credits";
}