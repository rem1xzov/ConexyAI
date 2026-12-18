using ConexyAI.Contract;
using ConexyAI.Extensions;
using ConexyAI.Service.Payments;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ConexyAI.Controller;

[ApiController]
[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PaymentReceiptsController(NpdReceiptService receipts) : ControllerBase
{
    [HttpGet("api/payments/history")]
    public async Task<ActionResult<ReceiptPage<PaymentHistoryItem>>> History(
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
    {
        if (!User.TryGetUserId(out var owner)) return Unauthorized();
        return Ok(await receipts.HistoryAsync(owner, page, pageSize, ct));
    }

    [HttpGet("api/admin/payment-receipts")]
    public async Task<ActionResult<ReceiptPage<AdminPaymentReceiptItem>>> AdminQueue(
        [FromQuery] string mode = "attention", [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20, CancellationToken ct = default)
    {
        if (!User.IsAdmin() || !User.TryGetUserId(out _)) return Forbid();
        if (mode is not ("attention" or "sent")) return BadRequest(new { error = "RECEIPT_QUEUE_MODE_INVALID" });
        return Ok(await receipts.AdminQueueAsync(mode == "sent", page, pageSize, ct));
    }

    [HttpPost("api/admin/payment-receipts/{id:guid}/send")]
    [Consumes("application/json")]
    [RequestSizeLimit(2048)]
    public async Task<ActionResult<AdminPaymentReceiptItem>> Send(
        Guid id, [FromBody] SendPaymentReceiptRequest request, CancellationToken ct)
    {
        if (!User.IsAdmin() || !User.TryGetUserId(out var admin)) return Forbid();
        try { return Ok(await receipts.SendAsync(id, admin, request.OfficialUrl, ct)); }
        catch (ReceiptOrderException ex) { return ReceiptError(ex.Code); }
    }

    [HttpPost("api/admin/payment-receipts/{id:guid}/confirm-sent")]
    [Consumes("application/json")]
    [RequestSizeLimit(2048)]
    public async Task<ActionResult<AdminPaymentReceiptItem>> ConfirmSent(Guid id, CancellationToken ct)
    {
        if (!User.IsAdmin() || !User.TryGetUserId(out var admin)) return Forbid();
        try { return Ok(await receipts.ConfirmSentAsync(id, admin, ct)); }
        catch (ReceiptOrderException ex) { return ReceiptError(ex.Code); }
    }

    private ActionResult ReceiptError(string code) => code switch
    {
        NpdReceiptService.NotFound => NotFound(new { error = code }),
        NpdReceiptService.InvalidLink => BadRequest(new { error = code }),
        _ => Conflict(new { error = code }),
    };
}
