using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Xunit;
using static ControlResell.Sdk.Tests.StubHandler;

namespace ControlResell.Sdk.Tests;

public class ClientTests
{
    private const string Key = "cr_test_secret";

    private static string ItemJson(long id, string sex = "WOMEN") =>
        "{\"id\":" + id + ",\"name\":\"Jacket\",\"sku\":null,\"description\":null,\"photos\":[],\"categoryId\":null,\"brandId\":null," +
        "\"sizeId\":null,\"colorIds\":[],\"state\":null,\"sex\":\"" + sex + "\",\"labels\":[],\"sold\":false,\"materialIds\":[]," +
        "\"enumValues\":[],\"attributes\":[],\"customFields\":[],\"estimatedPrice\":{\"amount\":\"12.50\",\"currency\":\"EUR\"}," +
        "\"purchasePrice\":null,\"purchaseDate\":null,\"sellingPrice\":null,\"sellingDate\":null," +
        "\"createdAt\":\"2026-10-20T10:00:00Z\",\"updatedAt\":\"2026-10-20T10:00:00Z\",\"unknownField\":1}";

    private static string ItemPageJson(string? next, params long[] ids) =>
        "{\"data\":[" + string.Join(",", ids.Select(id => ItemJson(id))) + "],\"nextCursor\":" + (next == null ? "null" : "\"" + next + "\"") + "}";

    private static (ControlResellClient Client, StubHandler Stub, List<TimeSpan> Delays) NewClient(Func<Seen, HttpResponseMessage> answer, int maxRetries = 2)
    {
        var stub = new StubHandler(answer);
        var delays = new List<TimeSpan>();
        var options = new ControlResellOptions
        {
            BaseUrl = "https://api.test",
            InnerHandler = stub,
            MaxRetries = maxRetries,
            BaseDelay = TimeSpan.FromMilliseconds(10),
            MaxDelay = TimeSpan.FromSeconds(5),
            Delay = (delay, _) => { delays.Add(delay); return Task.CompletedTask; },
        };
        return (new ControlResellClient(Key, options), stub, delays);
    }

    [Fact]
    public async Task A_call_sends_the_key_and_the_user_agent_to_the_base_url()
    {
        var (client, stub, _) = NewClient(_ => Json(new { id = 1, username = "seller", currency = "EUR", unknownField = true }));
        var me = await client.Me.GetMeAsync();
        Assert.Equal("seller", me.Username);
        var request = Assert.Single(stub.Requests);
        Assert.Equal("https://api.test/api/public/v1/me", request.Uri.ToString());
        Assert.Equal("Bearer " + Key, request.Header("Authorization"));
        Assert.Equal("controlresell-csharp/1.2.0", request.Header("User-Agent"));
        Assert.Null(request.Header("Idempotency-Key"));
    }

    [Fact]
    public void The_key_comes_from_the_environment_when_none_is_given_and_is_required()
    {
        var previous = Environment.GetEnvironmentVariable("CONTROLRESELL_API_KEY");
        try
        {
            Environment.SetEnvironmentVariable("CONTROLRESELL_API_KEY", null);
            Assert.Throws<ArgumentException>(() => new ControlResellClient());
            Environment.SetEnvironmentVariable("CONTROLRESELL_API_KEY", "cr_env");
            using var client = new ControlResellClient();
            Assert.NotNull(client.Items);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CONTROLRESELL_API_KEY", previous);
        }
    }

    [Fact]
    public async Task Publish_price_drop_and_republish_carry_scheduledAt()
    {
        const string receipt = "{\"itemId\":7,\"action\":\"publish\",\"accountIds\":[\"3f2c1c0e-5b7a-4a3e-9d1e-0a1b2c3d4e5f\"],\"scheduledAt\":\"2026-11-01T09:30:00Z\"}";
        var (client, stub, _) = NewClient(_ => Json(receipt, HttpStatusCode.Accepted));
        var at = new DateTimeOffset(2026, 11, 1, 9, 30, 0, TimeSpan.Zero);
        var account = Guid.Parse("3f2c1c0e-5b7a-4a3e-9d1e-0a1b2c3d4e5f");

        var result = await client.Items.PublishItemAsync(7, new PublishRequest { AccountIds = new[] { account }, ScheduledAt = at });
        await client.Items.DropItemPriceAsync(7, new PriceDropRequest { Type = "percent", Value = "10", ScheduledAt = at });
        await client.Items.RepublishItemAsync(7, new RepublishRequest { ScheduledAt = at });

        Assert.Equal(at, result.ScheduledAt);
        Assert.Equal(3, stub.Requests.Count);
        foreach (var request in stub.Requests)
        {
            using var body = System.Text.Json.JsonDocument.Parse(request.Body);
            Assert.Equal(at, body.RootElement.GetProperty("scheduledAt").GetDateTimeOffset());
        }
    }

    [Fact]
    public async Task An_error_is_typed_by_its_status_with_its_code_params_and_request_id()
    {
        var (client, stub, _) = NewClient(_ => Error("item_not_found", HttpStatusCode.NotFound));
        var error = await Assert.ThrowsAsync<NotFoundException>(() => client.Items.GetItemAsync(1));
        Assert.Equal(404, error.Status);
        Assert.Equal("item_not_found", error.Code);
        Assert.Equal("req-1", error.RequestId);
        Assert.Equal("name", error.Params["field"]);
        Assert.DoesNotContain(Key, error.ToString());
        Assert.Single(stub.Requests);
    }

    [Theory]
    [InlineData(400, typeof(BadRequestException))]
    [InlineData(401, typeof(AuthenticationException))]
    [InlineData(402, typeof(PaymentRequiredException))]
    [InlineData(403, typeof(PermissionDeniedException))]
    [InlineData(409, typeof(ConflictException))]
    [InlineData(422, typeof(UnprocessableEntityException))]
    [InlineData(500, typeof(ServerException))]
    [InlineData(418, typeof(ControlResellException))]
    public async Task Each_status_has_its_error_and_an_unknown_code_is_kept(int status, Type type)
    {
        var (client, _, _) = NewClient(_ => Error("a_code_from_the_future", (HttpStatusCode)status));
        var error = await Assert.ThrowsAnyAsync<ControlResellException>(() => client.Items.GetItemAsync(1));
        Assert.Equal(type, error.GetType());
        Assert.Equal("a_code_from_the_future", error.Code);
    }

    [Fact]
    public async Task An_error_without_the_envelope_is_still_typed()
    {
        var (client, _, _) = NewClient(_ => Json("<html>forbidden</html>", HttpStatusCode.Forbidden));
        var error = await Assert.ThrowsAsync<PermissionDeniedException>(() => client.Items.GetItemAsync(1));
        Assert.Equal("http_403", error.Code);
        Assert.Null(error.RequestId);
    }

    [Fact]
    public async Task A_rate_limit_is_retried_after_Retry_After_then_succeeds()
    {
        var calls = 0;
        var (client, _, delays) = NewClient(_ => ++calls == 1
            ? Error("rate_limited", (HttpStatusCode)429, ("Retry-After", "2"))
            : Json(new { data = Array.Empty<object>(), nextCursor = (string?)null }));
        await client.Accounts.ListAccountsAsync();
        Assert.Equal(2, calls);
        Assert.Equal(new[] { TimeSpan.FromSeconds(2) }, delays);
    }

    [Fact]
    public async Task A_rate_limit_after_the_retries_is_a_RateLimitException_with_its_retryAfter()
    {
        var calls = 0;
        var (client, _, _) = NewClient(_ => { calls++; return Error("rate_limited", (HttpStatusCode)429, ("Retry-After", "3")); });
        var error = await Assert.ThrowsAsync<RateLimitException>(() => client.Accounts.ListAccountsAsync());
        Assert.Equal(TimeSpan.FromSeconds(3), error.RetryAfter);
        Assert.Equal(3, calls); // the first attempt and two retries
    }

    [Fact]
    public async Task Without_Retry_After_the_delay_grows_exponentially_with_some_jitter()
    {
        var (client, _, delays) = NewClient(_ => Error("unavailable", HttpStatusCode.ServiceUnavailable));
        await Assert.ThrowsAsync<ServerException>(() => client.Me.GetMeAsync());
        Assert.Equal(2, delays.Count);
        Assert.InRange(delays[0].TotalMilliseconds, 10, 15);
        Assert.InRange(delays[1].TotalMilliseconds, 20, 25);
    }

    [Theory]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task A_gateway_or_availability_error_is_retried(int status)
    {
        var calls = 0;
        var (client, _, _) = NewClient(_ => ++calls == 1 ? Error("x", (HttpStatusCode)status) : Json(new { id = 1, username = "u", currency = "EUR" }));
        await client.Me.GetMeAsync();
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task A_POST_keeps_the_same_generated_idempotency_key_and_body_across_retries()
    {
        var calls = 0;
        var (client, stub, _) = NewClient(_ => ++calls < 3 ? Error("unavailable", HttpStatusCode.ServiceUnavailable) : Json(ItemJson(7), HttpStatusCode.Created));
        var item = await client.Items.CreateItemAsync(new ItemCreateRequest { Name = "Jacket" });
        Assert.Equal(7, item.Id);
        Assert.Equal(3, stub.Requests.Count);
        var keys = stub.Requests.Select(r => r.Header("Idempotency-Key")).ToList();
        Assert.NotNull(keys[0]);
        Assert.All(keys, key => Assert.Equal(keys[0], key));
        var guid = Guid.Parse(keys[0]!);
        Assert.Equal('4', guid.ToString()[14]); // UUID v4
        Assert.All(stub.Requests, r => Assert.Equal(stub.Requests[0].Body, r.Body));
        Assert.Contains("\"name\":\"Jacket\"", stub.Requests[0].Body);
    }

    [Fact]
    public async Task Two_calls_get_two_different_keys()
    {
        var (client, stub, _) = NewClient(_ => Json(ItemJson(7), HttpStatusCode.Created));
        await client.Items.CreateItemAsync(new ItemCreateRequest { Name = "a" });
        await client.Items.CreateItemAsync(new ItemCreateRequest { Name = "b" });
        Assert.NotEqual(stub.Requests[0].Header("Idempotency-Key"), stub.Requests[1].Header("Idempotency-Key"));
    }

    [Fact]
    public async Task The_key_chosen_by_the_caller_is_used_on_every_attempt()
    {
        var calls = 0;
        var (client, stub, _) = NewClient(_ => ++calls < 2 ? Error("unavailable", HttpStatusCode.BadGateway) : Json(ItemJson(7), HttpStatusCode.Created));
        using (IdempotencyScope.Use("import-42"))
        {
            await client.Items.CreateItemAsync(new ItemCreateRequest { Name = "a" });
        }
        Assert.All(stub.Requests, r => Assert.Equal("import-42", r.Header("Idempotency-Key")));
        await client.Items.CreateItemAsync(new ItemCreateRequest { Name = "b" });
        Assert.NotEqual("import-42", stub.Requests.Last().Header("Idempotency-Key"));
    }

    [Fact]
    public async Task A_500_is_never_retried()
    {
        var (client, stub, _) = NewClient(_ => Error("internal_error", HttpStatusCode.InternalServerError));
        await Assert.ThrowsAsync<ServerException>(() => client.Items.CreateItemAsync(new ItemCreateRequest { Name = "a" }));
        await Assert.ThrowsAsync<ServerException>(() => client.Items.GetItemAsync(1));
        Assert.Equal(2, stub.Requests.Count);
    }

    [Fact]
    public async Task A_409_idempotency_in_progress_is_retried_but_another_409_is_not()
    {
        var calls = 0;
        var (client, _, delays) = NewClient(_ => ++calls == 1 ? Error("idempotency_in_progress", HttpStatusCode.Conflict) : Json(ItemJson(7), HttpStatusCode.Created));
        await client.Items.CreateItemAsync(new ItemCreateRequest { Name = "a" });
        Assert.Equal(2, calls);
        Assert.Single(delays);

        calls = 0;
        var other = NewClient(_ => { calls++; return Error("idempotency_key_reused", HttpStatusCode.Conflict); });
        var error = await Assert.ThrowsAsync<ConflictException>(() => other.Client.Items.CreateItemAsync(new ItemCreateRequest { Name = "a" }));
        Assert.Equal("idempotency_key_reused", error.Code);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task The_webhook_test_is_only_retried_on_a_429()
    {
        var id = Guid.NewGuid();
        var calls = 0;
        var (client, _, _) = NewClient(_ => { calls++; return Error("unavailable", HttpStatusCode.ServiceUnavailable); });
        await Assert.ThrowsAsync<ServerException>(() => client.Webhooks.TestWebhookEndpointAsync(id));
        Assert.Equal(1, calls);

        calls = 0;
        var limited = NewClient(_ => ++calls == 1 ? Error("rate_limited", (HttpStatusCode)429, ("Retry-After", "0")) : Json(new { delivered = true }));
        try { await limited.Client.Webhooks.TestWebhookEndpointAsync(id); } catch (ControlResellException) { /* the answer's shape is not the point */ }
        Assert.Equal(2, calls);

        calls = 0;
        var network = NewClient(_ => { calls++; throw new HttpRequestException("reset"); });
        await Assert.ThrowsAsync<ConnectionException>(() => network.Client.Webhooks.TestWebhookEndpointAsync(id));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task A_network_error_is_retried_then_becomes_a_ConnectionException_without_the_key()
    {
        var calls = 0;
        var (client, _, _) = NewClient(_ => { calls++; throw new HttpRequestException("connection refused"); });
        var error = await Assert.ThrowsAsync<ConnectionException>(() => client.Me.GetMeAsync());
        Assert.Equal(3, calls);
        Assert.Contains("connection refused", error.Message);
        Assert.DoesNotContain(Key, error.ToString());

        calls = 0;
        var recovered = NewClient(_ => ++calls == 1 ? throw new HttpRequestException("reset") : Json(new { id = 1, username = "u", currency = "EUR" }));
        Assert.Equal("u", (await recovered.Client.Me.GetMeAsync()).Username);
    }

    [Fact]
    public async Task Retries_can_be_turned_off()
    {
        var (client, stub, _) = NewClient(_ => Error("unavailable", HttpStatusCode.ServiceUnavailable), maxRetries: 0);
        await Assert.ThrowsAsync<ServerException>(() => client.Me.GetMeAsync());
        Assert.Single(stub.Requests);
    }

    [Fact]
    public async Task An_item_is_read_with_its_amount_as_a_decimal_string_and_unknown_values_are_tolerated()
    {
        var (client, _, _) = NewClient(_ => Json(ItemJson(42, sex: "A_SEX_ADDED_LATER")));
        var item = await client.Items.GetItemAsync(42);
        Assert.Equal(42, item.Id);
        Assert.Equal("Jacket", item.Name);
        Assert.Null(item.Sku);
        Assert.Equal("12.50", item.EstimatedPrice!.Amount); // never a float
        Assert.Equal("EUR", item.EstimatedPrice.Currency);
        Assert.Null(item.PurchasePrice);
        Assert.Equal("A_SEX_ADDED_LATER", item.Sex);
        Assert.Equal(new DateTimeOffset(2026, 10, 20, 10, 0, 0, TimeSpan.Zero), item.CreatedAt);
    }

    [Fact]
    public async Task Pagination_follows_the_cursor_over_two_pages_with_the_same_filters()
    {
        var (client, stub, _) = NewClient(request => request.Uri.Query.Contains("cursor=c1") ? Json(ItemPageJson(null, 3)) : Json(ItemPageJson("c1", 1, 2)));
        var ids = new List<long>();
        await foreach (var item in client.Items.ListAllItemsAsync(sold: false, limit: 2)) ids.Add(item.Id);
        Assert.Equal(new long[] { 1, 2, 3 }, ids);
        Assert.Equal(2, stub.Requests.Count);
        Assert.All(stub.Requests, r => Assert.Contains("sold=false", r.Uri.Query));
        Assert.All(stub.Requests, r => Assert.Contains("limit=2", r.Uri.Query));
        Assert.DoesNotContain("cursor", stub.Requests[0].Uri.Query);
        Assert.Contains("cursor=c1", stub.Requests[1].Uri.Query);
    }

    [Fact]
    public async Task The_generic_Paginate_helper_stops_when_there_is_no_next_cursor()
    {
        var pages = new Dictionary<string, ItemPage>
        {
            [""] = new ItemPage { Data = new[] { new Item { Id = 1 } }, NextCursor = "n" },
            ["n"] = new ItemPage { Data = new[] { new Item { Id = 2 } }, NextCursor = "" },
        };
        var asked = new List<string?>();
        var ids = new List<long>();
        await foreach (var item in Pagination.Paginate<Item>((cursor, _) => { asked.Add(cursor); return Task.FromResult<ICursorPage<Item>>(pages[cursor ?? ""]); })) ids.Add(item.Id);
        Assert.Equal(new long[] { 1, 2 }, ids);
        Assert.Equal(new string?[] { null, "n" }, asked);
    }

    [Fact]
    public void Every_generated_page_with_a_cursor_is_a_cursor_page()
    {
        var pages = typeof(ItemPage).Assembly.GetTypes()
            .Where(t => t.Namespace == "ControlResell.Sdk" && t.Name.EndsWith("Page") && t.GetProperty("NextCursor") != null)
            .ToList();
        Assert.True(pages.Count >= 14, "pages found: " + pages.Count);
        Assert.All(pages, page => Assert.Contains(page.GetInterfaces(), i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICursorPage<>)));
    }

    [Fact]
    public async Task A_client_over_an_injected_HttpClient_works_with_the_handler_in_its_pipeline()
    {
        var stub = new StubHandler(_ => Json(new { id = 1, username = "seller", currency = "EUR" }));
        var options = new ControlResellOptions { ApiKey = Key, Delay = (_, _) => Task.CompletedTask };
        using var http = new HttpClient(new ControlResellHandler(options, stub)) { BaseAddress = new Uri("https://api.test/") };
        using var client = new ControlResellClient(http);
        Assert.Equal("seller", (await client.Me.GetMeAsync()).Username);
        Assert.Equal("Bearer " + Key, stub.Requests.Single().Header("Authorization"));
    }

    private static readonly Guid Id = Guid.Parse("0b6f3c1e-8d43-4a4c-9a55-7f1f2c3d4e5f");

    public static IEnumerable<object[]> NewRoutes()
    {
        var id = Id.ToString();
        var routes = new (string Method, string Path, bool Idempotent, Func<ControlResellClient, Task> Call)[]
        {
            ("PATCH", "/me", false, c => c.Me.UpdateMeAsync(new MeUpdateRequest())),
            ("GET", "/subscription", false, c => c.Me.GetSubscriptionAsync()),
            ("PUT", "/subscription/cancellation", false, c => c.Me.CancelSubscriptionAsync(new SubscriptionCancellationRequest())),
            ("DELETE", "/subscription/cancellation", false, c => c.Me.UndoSubscriptionCancellationAsync()),
            ("PUT", "/subscription/pause", false, c => c.Me.PauseSubscriptionAsync(new SubscriptionPauseRequest())),
            ("DELETE", "/subscription/pause", false, c => c.Me.ResumeSubscriptionAsync()),
            ("GET", "/goals", false, c => c.Me.GetGoalsAsync()),
            ("PATCH", "/goals", false, c => c.Me.UpdateGoalsAsync(new GoalsUpdateRequest())),
            ("GET", "/notifications/settings", false, c => c.Notifications.GetNotificationSettingsAsync()),
            ("PATCH", "/notifications/settings", false, c => c.Notifications.UpdateNotificationSettingsAsync(new NotificationSettingsUpdateRequest())),
            ("DELETE", $"/accounts/{id}/lock", false, c => c.Accounts.UnlockAccountAsync(Id)),
            ("DELETE", $"/accounts/{id}/restriction", false, c => c.Accounts.LiftAccountRestrictionAsync(Id)),
            ("GET", $"/accounts/{id}/closet-promotion", false, c => c.Accounts.GetClosetPromotionAsync(Id)),
            ("PUT", $"/accounts/{id}/closet-promotion/auto", false, c => c.Accounts.SetClosetPromotionAutoAsync(Id, new ClosetPromotionAutoRequest())),
            ("DELETE", $"/items/42/listings/{id}", false, c => c.Items.DeleteItemListingAsync(42, Id)),
            ("GET", "/items/42/price-estimation", false, c => c.Items.GetItemPriceEstimationAsync(42)),
            ("POST", "/items/42/price-estimation/simulate", true, c => c.Items.SimulateItemPriceEstimationAsync(42, new ItemPriceSimulationRequest())),
            ("POST", "/items/42/update-listings", true, c => c.Items.UpdateItemListingsAsync(42)),
            ("POST", "/items/42/cancel", true, c => c.Items.CancelItemActionAsync(42, new CancelActionRequest())),
            ("PATCH", "/items/42/platform-listings/vinted", false, c => c.Items.UpdatePlatformListingAsync(42, "vinted", new PlatformListingUpdateRequest())),
            ("POST", "/items/42/analysis", true, c => c.Items.AnalyzeItemAsync(42)),
            ("GET", "/items/42/analysis", false, c => c.Items.GetItemAnalysisAsync(42)),
            ("GET", "/items/ai-analysis-settings", false, c => c.Items.GetAiAnalysisSettingsAsync()),
            ("PUT", "/items/ai-analysis-settings", false, c => c.Items.UpdateAiAnalysisSettingsAsync(new AiAnalysisSettingsUpdateRequest())),
            ("POST", "/items/purchase-prices/simulate", true, c => c.Items.SimulatePurchasePricesAsync(new PurchasePriceSimulationRequest())),
            ("POST", "/items/purchase-prices/apply", true, c => c.Items.ApplyPurchasePricesAsync(new PurchasePriceApplicationRequest())),
            ("POST", "/items/analysis", true, c => c.Items.CreateItemFromPhotosAsync(new ItemFromPhotosRequest())),
            ("GET", $"/conversations/{id}/items", false, c => c.Conversations.ListConversationItemsAsync(Id)),
            ("PUT", $"/conversations/{id}/offers/{id}", false, c => c.Conversations.AnswerOfferAsync(Id, Id, new AnswerOfferRequest())),
            ("PUT", $"/conversations/{id}/ai", false, c => c.Conversations.SetConversationAiAsync(Id, new ConversationAiRequest())),
            ("POST", $"/conversations/{id}/shipping-extension", true, c => c.Conversations.RequestShippingExtensionAsync(Id, new ShippingExtensionRequest())),
            ("GET", $"/conversations/{id}/shipping-extension", false, c => c.Conversations.GetShippingExtensionAsync(Id)),
            ("GET", "/orders/label-settings", false, c => c.Orders.GetLabelSettingsAsync()),
            ("PUT", "/orders/label-settings", false, c => c.Orders.UpdateLabelSettingsAsync(new LabelSettingsUpdateRequest())),
            ("POST", $"/orders/{id}/invoice", true, c => c.Orders.MakeOrderInvoiceAsync(Id)),
            ("POST", "/saved-filters", true, c => c.SavedFilters.CreateSavedFilterAsync(new SavedFilterCreateRequest())),
            ("PUT", $"/saved-filters/{id}", false, c => c.SavedFilters.UpdateSavedFilterAsync(Id, new SavedFilterUpdateRequest())),
            ("POST", "/files", true, c => c.Files.UploadFileAsync(new FileUploadRequest())),
            ("POST", "/files/import", true, c => c.Files.ImportFileAsync(new FileImportRequest { Url = "https://example.com/a.jpg" })),
            ("GET", $"/files/{id}", false, c => c.Files.GetFileAsync(Id)),
            ("GET", "/ai-photos/offer", false, c => c.AiPhotos.GetAiPhotoOfferAsync()),
            ("POST", "/ai-photos", true, c => c.AiPhotos.CreateAiPhotoAsync(new AiPhotoCreateRequest())),
            ("GET", $"/ai-photos/{id}", false, c => c.AiPhotos.GetAiPhotoAsync(Id)),
            ("POST", $"/ai-photos/{id}/keep", true, c => c.AiPhotos.KeepAiPhotoAsync(Id)),
            ("POST", $"/ai-photos/{id}/discard", true, c => c.AiPhotos.DiscardAiPhotoAsync(Id)),
        };
        foreach (var (method, path, idempotent, call) in routes) yield return new object[] { method, path, idempotent, call };
    }

    [Theory]
    [MemberData(nameof(NewRoutes))]
    public async Task A_new_route_uses_its_method_and_path(string method, string path, bool idempotent, Func<ControlResellClient, Task> call)
    {
        // The generated client accepts the documented status of each route only.
        var status = path switch
        {
            "/files" or "/files/import" or "/saved-filters" or "/items/analysis" => HttpStatusCode.Created,
            "/items/42/update-listings" or "/ai-photos" => HttpStatusCode.Accepted,
            "/items/42/analysis" when method == "POST" => HttpStatusCode.Accepted,
            _ when path.EndsWith("/shipping-extension") && method == "POST" => HttpStatusCode.Accepted,
            _ when path.StartsWith("/items/42/listings/") => HttpStatusCode.Accepted,
            _ when path.EndsWith("/lock") || path.EndsWith("/restriction") => HttpStatusCode.NoContent,
            _ => HttpStatusCode.OK,
        };
        var (client, stub, _) = NewClient(_ => status == HttpStatusCode.NoContent ? new HttpResponseMessage(status) : Json("{}", status));
        await call(client);
        var request = Assert.Single(stub.Requests);
        Assert.Equal(method, request.Method.Method);
        Assert.Equal("/api/public/v1" + path, request.Uri.AbsolutePath);
        Assert.Equal(idempotent, request.Header("Idempotency-Key") != null);
    }

    [Fact]
    public async Task DeleteAccount_sends_the_name_and_resolves_on_204_and_a_refusal_is_typed()
    {
        var (client, stub, _) = NewClient(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        await client.Accounts.DeleteAccountAsync(Id, "My closet");
        await client.SavedFilters.DeleteSavedFilterAsync(Id);
        Assert.Equal("DELETE", stub.Requests[0].Method.Method);
        Assert.Equal("name=My%20closet", stub.Requests[0].Uri.Query.TrimStart('?'));
        Assert.Equal("/api/public/v1/saved-filters/" + Id, stub.Requests[1].Uri.AbsolutePath);

        var (refused, _, _) = NewClient(_ => Error("account_name_mismatch", HttpStatusCode.UnprocessableEntity));
        var error = await Assert.ThrowsAsync<UnprocessableEntityException>(() => refused.Accounts.DeleteAccountAsync(Id, "x"));
        Assert.Equal("account_name_mismatch", error.Code);
    }

    [Fact]
    public async Task A_new_write_keeps_the_same_idempotency_key_across_retries()
    {
        var calls = 0;
        var (client, stub, _) = NewClient(_ => ++calls == 1 ? Error("unavailable", HttpStatusCode.ServiceUnavailable) : Json("{}", HttpStatusCode.Accepted));
        await client.AiPhotos.CreateAiPhotoAsync(new AiPhotoCreateRequest());
        Assert.Equal(2, stub.Requests.Count);
        Assert.NotNull(stub.Requests[0].Header("Idempotency-Key"));
        Assert.Equal(stub.Requests[0].Header("Idempotency-Key"), stub.Requests[1].Header("Idempotency-Key"));
    }

    private static string PageJson(string? next, string id) =>
        "{\"data\":[{\"id\":\"" + id + "\"}],\"nextCursor\":" + (next == null ? "null" : "\"" + next + "\"") + "}";

    public static IEnumerable<object[]> NewPagination()
    {
        yield return new object[] { "/activity", (Func<ControlResellClient, IAsyncEnumerable<object>>)(c => c.Activity.ListAllActivityAsync(kinds: new[] { "PUBLICATION" }, limit: 1)) };
        yield return new object[] { "/items/42/history", (Func<ControlResellClient, IAsyncEnumerable<object>>)(c => c.Items.ListAllItemHistoryAsync(42, limit: 1)) };
        yield return new object[] { "/saved-filters", (Func<ControlResellClient, IAsyncEnumerable<object>>)(c => c.SavedFilters.ListAllSavedFiltersAsync(limit: 1)) };
        yield return new object[] { "/ai-photos", (Func<ControlResellClient, IAsyncEnumerable<object>>)(c => c.AiPhotos.ListAllAiPhotosAsync(42, limit: 1)) };
        yield return new object[] { "/ai-photos/republication-backgrounds", (Func<ControlResellClient, IAsyncEnumerable<object>>)(c => c.AiPhotos.ListAllAiRepublicationBackgroundsAsync(limit: 1)) };
    }

    [Theory]
    [MemberData(nameof(NewPagination))]
    public async Task A_new_list_follows_the_cursor_with_the_same_filters(string path, Func<ControlResellClient, IAsyncEnumerable<object>> iterate)
    {
        var (client, stub, _) = NewClient(request => request.Uri.Query.Contains("cursor=")
            ? Json(PageJson(null, "00000000-0000-4000-8000-000000000002"))
            : Json(PageJson("c2", "00000000-0000-4000-8000-000000000001")));
        var count = 0;
        await foreach (var _ in iterate(client)) count++;
        Assert.Equal(2, count);
        Assert.Equal(2, stub.Requests.Count);
        Assert.Equal("/api/public/v1" + path, stub.Requests[0].Uri.AbsolutePath);
        Assert.Contains("cursor=c2", stub.Requests[1].Uri.Query);
        Assert.Equal(stub.Requests[0].Uri.Query.TrimStart('?'), stub.Requests[1].Uri.Query.TrimStart('?').Replace("&cursor=c2", "").Replace("cursor=c2&", "").Replace("cursor=c2", ""));
    }
}
