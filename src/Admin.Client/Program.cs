using System.Net.Http.Json;
using System.Text.Json;

var apiBaseUrl = Environment.GetEnvironmentVariable("API_BASE_URL") ?? "http://localhost:5080";
using var http = new HttpClient { BaseAddress = new Uri(apiBaseUrl) };

var jsonOptions = new JsonSerializerOptions
{
    PropertyNameCaseInsensitive = true,
    WriteIndented = true
};

Console.OutputEncoding = System.Text.Encoding.UTF8;
Console.WriteLine("=================================================");
Console.WriteLine("   ADMIN CLIENT - HE THONG GUI THONG BAO HANG LOAT");
Console.WriteLine($"   API Base URL: {apiBaseUrl}");
Console.WriteLine("=================================================");

while (true)
{
    Console.WriteLine();
    Console.WriteLine("1. Xem danh sach nguoi nhan mau");
    Console.WriteLine("2. Them nguoi nhan moi");
    Console.WriteLine("3. Tao chien dich moi (dung tat ca nguoi nhan mau)");
    Console.WriteLine("4. Tao chien dich moi (tu nhap danh sach nguoi nhan)");
    Console.WriteLine("5. Xem danh sach chien dich (Pending / Sent / Failed)");
    Console.WriteLine("6. Bat dau gui chien dich (/start)");
    Console.WriteLine("7. Xem chi tiet ket qua gui (/deliveries)");
    Console.WriteLine("8. Chay lai cac job loi (/retry-failed)");
    Console.WriteLine("0. Thoat");
    Console.Write("Chon chuc nang: ");

    var choice = Console.ReadLine()?.Trim();
    Console.WriteLine();

    try
    {
        switch (choice)
        {
            case "1":
                await ListRecipientsAsync(http, jsonOptions);
                break;
            case "2":
                await AddRecipientAsync(http);
                break;
            case "3":
                await CreateCampaignWithAllRecipientsAsync(http, jsonOptions);
                break;
            case "4":
                await CreateCampaignManualAsync(http, jsonOptions);
                break;
            case "5":
                await ListCampaignsAsync(http, jsonOptions);
                break;
            case "6":
                await StartCampaignAsync(http);
                break;
            case "7":
                await ListDeliveriesAsync(http, jsonOptions);
                break;
            case "8":
                await RetryFailedAsync(http);
                break;
            case "0":
                return;
            default:
                Console.WriteLine("Lua chon khong hop le.");
                break;
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[LOI] {ex.Message}");
    }
}

static async Task ListRecipientsAsync(HttpClient http, JsonSerializerOptions options)
{
    var list = await http.GetFromJsonAsync<List<RecipientDto>>("/recipients", options) ?? [];
    if (list.Count == 0)
    {
        Console.WriteLine("Chua co nguoi nhan nao.");
        return;
    }

    foreach (var r in list)
    {
        Console.WriteLine($"#{r.Id} | {r.FullName} | {r.Email} | {r.PhoneNumber}");
    }
}

static async Task AddRecipientAsync(HttpClient http)
{
    Console.Write("Ho ten: ");
    var name = Console.ReadLine()?.Trim() ?? "";
    Console.Write("Email: ");
    var email = Console.ReadLine()?.Trim() ?? "";
    Console.Write("So dien thoai: ");
    var phone = Console.ReadLine()?.Trim() ?? "";

    var res = await http.PostAsJsonAsync("/recipients", new { fullName = name, email, phoneNumber = phone });
    Console.WriteLine($"Status: {(int)res.StatusCode} {res.StatusCode}");
    Console.WriteLine(await res.Content.ReadAsStringAsync());
}

static async Task CreateCampaignWithAllRecipientsAsync(HttpClient http, JsonSerializerOptions options)
{
    Console.Write("Tieu de chien dich: ");
    var title = Console.ReadLine()?.Trim() ?? "";
    Console.Write("Noi dung thong bao: ");
    var message = Console.ReadLine()?.Trim() ?? "";
    Console.Write("Kenh (Email/Sms) [Email]: ");
    var channel = Console.ReadLine()?.Trim();
    if (string.IsNullOrWhiteSpace(channel)) channel = "Email";

    var payload = new
    {
        title,
        message,
        channel,
        useAllActiveRecipients = true
    };

    var res = await http.PostAsJsonAsync("/campaigns", payload);
    Console.WriteLine($"Status: {(int)res.StatusCode} {res.StatusCode}");
    var body = await res.Content.ReadAsStringAsync();
    if (res.IsSuccessStatusCode)
    {
        var dto = JsonSerializer.Deserialize<CampaignSummaryDto>(body, options);
        Console.WriteLine($"Da tao chien dich ID: {dto?.Id} (Tong nguoi nhan: {dto?.TotalRecipients})");
    }
    else
    {
        Console.WriteLine(body);
    }
}

static async Task CreateCampaignManualAsync(HttpClient http, JsonSerializerOptions options)
{
    Console.Write("Tieu de chien dich: ");
    var title = Console.ReadLine()?.Trim() ?? "";
    Console.Write("Noi dung thong bao: ");
    var message = Console.ReadLine()?.Trim() ?? "";
    Console.Write("Kenh (Email/Sms) [Email]: ");
    var channel = Console.ReadLine()?.Trim();
    if (string.IsNullOrWhiteSpace(channel)) channel = "Email";

    Console.WriteLine("Nhap danh sach dia chi (moi dong: Ten,Email/SDT). Nhap dong trong de ket thuc:");
    var recipients = new List<object>();
    while (true)
    {
        var line = Console.ReadLine();
        if (string.IsNullOrWhiteSpace(line)) break;
        var parts = line.Split(',', 2);
        if (parts.Length == 2)
        {
            recipients.Add(new { name = parts[0].Trim(), address = parts[1].Trim() });
        }
        else
        {
            recipients.Add(new { name = parts[0].Trim(), address = parts[0].Trim() });
        }
    }

    var payload = new { title, message, channel, recipients };
    var res = await http.PostAsJsonAsync("/campaigns", payload);
    Console.WriteLine($"Status: {(int)res.StatusCode} {res.StatusCode}");
    var body = await res.Content.ReadAsStringAsync();
    if (res.IsSuccessStatusCode)
    {
        var dto = JsonSerializer.Deserialize<CampaignSummaryDto>(body, options);
        Console.WriteLine($"Da tao chien dich ID: {dto?.Id} (Tong nguoi nhan: {dto?.TotalRecipients})");
    }
    else
    {
        Console.WriteLine(body);
    }
}

static async Task ListCampaignsAsync(HttpClient http, JsonSerializerOptions options)
{
    var list = await http.GetFromJsonAsync<List<CampaignSummaryDto>>("/campaigns", options) ?? [];
    if (list.Count == 0)
    {
        Console.WriteLine("Chua co chien dich nao.");
        return;
    }

    foreach (var c in list)
    {
        Console.WriteLine(
            $"{c.Id} | {c.Title} | {c.Channel} | {c.Status} | Total={c.TotalRecipients} (Pending={c.PendingCount}, Sent={c.SentCount}, Failed={c.FailedCount})");
    }
}

static async Task StartCampaignAsync(HttpClient http)
{
    Console.Write("Nhap Campaign ID: ");
    var id = Console.ReadLine()?.Trim();
    var res = await http.PostAsync($"/campaigns/{id}/start", null);
    Console.WriteLine($"Status: {(int)res.StatusCode} {res.StatusCode}");
    Console.WriteLine(await res.Content.ReadAsStringAsync());
}

static async Task ListDeliveriesAsync(HttpClient http, JsonSerializerOptions options)
{
    Console.Write("Nhap Campaign ID: ");
    var id = Console.ReadLine()?.Trim();
    Console.Write("Loc theo status (Pending/Sent/Failed, bo trong = tat ca): ");
    var status = Console.ReadLine()?.Trim();

    var url = string.IsNullOrWhiteSpace(status)
        ? $"/campaigns/{id}/deliveries"
        : $"/campaigns/{id}/deliveries?status={Uri.EscapeDataString(status)}";

    var res = await http.GetAsync(url);
    if (!res.IsSuccessStatusCode)
    {
        Console.WriteLine($"Status: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        return;
    }

    var list = await res.Content.ReadFromJsonAsync<List<DeliveryDto>>(options) ?? [];
    foreach (var d in list)
    {
        Console.WriteLine(
            $"{d.Id} | {d.Status,-7} | Attempt={d.AttemptCount} | {d.RecipientName} ({d.RecipientAddress}) | Worker={d.ProcessedBy ?? "-"} | Err={d.LastError ?? "-"}");
    }
}

static async Task RetryFailedAsync(HttpClient http)
{
    Console.Write("Nhap Campaign ID: ");
    var id = Console.ReadLine()?.Trim();
    var res = await http.PostAsync($"/campaigns/{id}/retry-failed", null);
    Console.WriteLine($"Status: {(int)res.StatusCode} {res.StatusCode}");
    Console.WriteLine(await res.Content.ReadAsStringAsync());
}

record RecipientDto(int Id, string FullName, string Email, string PhoneNumber, bool IsActive);

record CampaignSummaryDto(
    Guid Id,
    string Title,
    string Message,
    string Channel,
    string Status,
    int TotalRecipients,
    int PendingCount,
    int SentCount,
    int FailedCount);

record DeliveryDto(
    Guid Id,
    Guid CampaignId,
    string RecipientName,
    string RecipientAddress,
    string Channel,
    string Status,
    int AttemptCount,
    string? LastError,
    string? ProcessedBy,
    string CorrelationId);
