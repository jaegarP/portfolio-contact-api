using System.Text;
using System.Text.Json;
using ContactApi.Core;
using ContactApi.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace ContactApi.Tests;

public class OrderValidatorTests
{
    private static OrderRequest Valid() => new()
    {
        Kind = "order",
        Service = "Financial model",
        Name = "Mama Ngozi",
        Email = "ngozi@example.com",
        Summary = "I sell provisions and make about 2 million naira a month. I need a model for a bank loan.",
    };

    [Fact]
    public void Simple_order_is_accepted()
    {
        var r = OrderValidator.Validate(Valid());
        Assert.True(r.IsValid);
        Assert.Equal("Financial model", r.Order!.Service);
        Assert.Equal("Email", r.Order.ContactBy);
    }

    [Fact]
    public void Phone_only_is_enough_to_reach_the_customer()
    {
        var r = OrderValidator.Validate(Valid() with { Email = "", Phone = "+234 803 123 4567", ContactBy = "whatsapp" });
        Assert.True(r.IsValid);
        Assert.Equal("WhatsApp", r.Order!.ContactBy);
    }

    [Fact]
    public void Needs_email_or_phone()
    {
        var r = OrderValidator.Validate(Valid() with { Email = "", Phone = "" });
        Assert.False(r.IsValid);
        Assert.Contains("email", r.Errors.Keys);
    }

    [Fact]
    public void Unknown_service_is_rejected()
    {
        var r = OrderValidator.Validate(Valid() with { Service = "Buy crypto for me" });
        Assert.False(r.IsValid);
        Assert.Contains("service", r.Errors.Keys);
    }

    [Fact]
    public void Callback_needs_no_summary()
    {
        var r = OrderValidator.Validate(Valid() with { Kind = "callback", Service = "Not sure yet", Summary = "" });
        Assert.True(r.IsValid);
        Assert.True(r.Order!.IsCallback);
    }

    [Fact]
    public void Order_needs_a_few_words_about_the_need()
    {
        var r = OrderValidator.Validate(Valid() with { Summary = "" });
        Assert.False(r.IsValid);
        Assert.Contains("summary", r.Errors.Keys);
    }

    [Fact]
    public void Name_with_line_breaks_is_flattened_for_email_subjects()
    {
        var r = OrderValidator.Validate(Valid() with { Name = "Ada\r\nBcc: someone@example.com" });
        Assert.True(r.IsValid);
        Assert.DoesNotContain('\n', r.Order!.Name);
        Assert.DoesNotContain('\n', OrderEmailTemplate.TeamSubject(r.Order, "XO-1"));
    }

    [Fact]
    public void Confirmation_never_repeats_the_customers_message()
    {
        var o = OrderValidator.Validate(Valid() with { Summary = "Visit http://spam.example now" }).Order!;
        var text = OrderEmailTemplate.ConfirmPlainText(o, "XO-1", "within 2 working days");
        Assert.DoesNotContain("spam.example", text);
        Assert.Contains("XO-1", text);
        Assert.Contains("within 2 working days", text);
    }
}

public class OrderServiceTests
{
    private sealed class FakeStore : IMessageStore
    {
        public int Saved;
        public int Recent;
        public Task<int> CountRecentAsync(string ipHash, TimeSpan window, CancellationToken ct) => Task.FromResult(Recent);
        public Task<string> SaveAsync(ContactSubmission s, string ipHash, string? userAgent, CancellationToken ct) { Saved++; return Task.FromResult("id"); }
    }

    private sealed class FakeMailer : IOrderMailer
    {
        public int Team, Confirm;
        public Task SendToTeamAsync(OrderSubmission o, string reference, CancellationToken ct) { Team++; return Task.CompletedTask; }
        public Task SendConfirmationAsync(OrderSubmission o, string reference, CancellationToken ct) { Confirm++; return Task.CompletedTask; }
    }

    private static (OrderService, FakeStore, FakeMailer) Make()
    {
        var store = new FakeStore();
        var mailer = new FakeMailer();
        var options = new OrderOptions { AllowedOrigins = ["https://xolve-it.pages.dev"], NotifyEmail = "team@example.com" };
        return (new OrderService(store, mailer, options, new ContactOptions(), NullLogger<OrderService>.Instance), store, mailer);
    }

    private static IncomingContact Request(object body, string origin = "https://xolve-it.pages.dev")
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body));
        return new IncomingContact(origin, "1.2.3.4", "test", bytes.Length, new MemoryStream(bytes));
    }

    [Fact]
    public async Task Valid_order_is_stored_emailed_and_confirmed()
    {
        var (svc, store, mailer) = Make();
        var res = await svc.HandleAsync(Request(new { service = "Website", name = "Tunde", email = "t@example.com", summary = "A site for my bakery" }), default);
        Assert.Equal(200, res.StatusCode);
        Assert.Equal(1, store.Saved);
        Assert.Equal(1, mailer.Team);
        Assert.Equal(1, mailer.Confirm);
    }

    [Theory]
    [InlineData("order", "Package: Readiness Check")]
    [InlineData("callback", "")]
    public async Task Tax_setup_orders_and_call_backs_are_accepted(string kind, string details)
    {
        var (svc, store, mailer) = Make();
        var res = await svc.HandleAsync(Request(new { kind, service = "E-Invoicing and Tax Set-up", name = "Tunde", phone = "08031234567", summary = "I write invoices by hand", details }), default);
        Assert.Equal(200, res.StatusCode);
        Assert.Equal(1, store.Saved);
        Assert.Equal(1, mailer.Team);
        Assert.Contains("E-Invoicing and Tax Set-up", ContactApi.Core.Ops.OpsLists.Services);
    }

    [Theory]
    [InlineData("order", "Partner application: Partnership — Ada [XO-1]", "PARTNER APPLICATION")]
    [InlineData("callback", "Call-back request: Partnership — Ada [XO-1]", "CALL-BACK REQUEST")]
    public async Task Partner_applications_are_accepted_and_named_as_such(string kind, string subject, string heading)
    {
        var (svc, store, mailer) = Make();
        var res = await svc.HandleAsync(Request(new { kind, service = "Partnership", name = "Ada", email = "ada@example.com", phone = "08031234567", summary = "We make leather bags", details = "Brand: Ada Leather" }), default);
        Assert.Equal(200, res.StatusCode);
        Assert.Equal(1, store.Saved);
        Assert.Equal(1, mailer.Team);
        Assert.Equal(1, mailer.Confirm);
        Assert.Contains("Partnership", ContactApi.Core.Ops.OpsLists.Services);

        var o = OrderValidator.Validate(new OrderRequest { Kind = kind, Service = "partnership", Name = "Ada", Email = "ada@example.com", Phone = "08031234567", Summary = "We make leather bags" }).Order!;
        Assert.Equal(subject, OrderEmailTemplate.TeamSubject(o, "XO-1"));
        Assert.StartsWith(heading, OrderEmailTemplate.TeamPlainText(o, "XO-1"));
        Assert.DoesNotContain("leather", OrderEmailTemplate.ConfirmPlainText(o, "XO-1", "within 2 working days"));
    }

    [Fact]
    public async Task Phone_only_order_gets_no_confirmation_email()
    {
        var (svc, _, mailer) = Make();
        var res = await svc.HandleAsync(Request(new { service = "Website", name = "Tunde", phone = "08031234567", summary = "A site for my bakery" }), default);
        Assert.Equal(200, res.StatusCode);
        Assert.Equal(1, mailer.Team);
        Assert.Equal(0, mailer.Confirm);
    }

    [Fact]
    public async Task Other_sites_are_refused()
    {
        var (svc, store, _) = Make();
        var res = await svc.HandleAsync(Request(new { service = "Website", name = "X", email = "x@example.com", summary = "abc" }, "https://evil.example"), default);
        Assert.Equal(403, res.StatusCode);
        Assert.Equal(0, store.Saved);
    }

    [Fact]
    public async Task Rate_limit_applies()
    {
        var (svc, store, _) = Make();
        store.Recent = 99;
        var res = await svc.HandleAsync(Request(new { service = "Website", name = "X", email = "x@example.com", summary = "abc" }), default);
        Assert.Equal(429, res.StatusCode);
    }
}
