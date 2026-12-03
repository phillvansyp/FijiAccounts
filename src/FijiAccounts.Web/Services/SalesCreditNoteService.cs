using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using FijiAccounts.Domain.Accounting;
using FijiAccounts.Domain.Tax;
using FijiAccounts.Web.Data;

namespace FijiAccounts.Web.Services;

public sealed record SalesCreditNoteRequest(
    Guid OrganisationId,
    Guid SalesInvoiceId,
    DateOnly Date,
    string Reason,
    decimal Amount,
    bool RestockTrackedItems,
    decimal? VatAmount = null);

public sealed class SalesCreditNoteService(ApplicationDbContext db, TenantAccessService access, JournalPostingService posting)
{
    public async Task<SalesCreditNote> CreateAsync(string userId, SalesCreditNoteRequest request, CancellationToken ct = default)
    {
        if (!await access.CanPostJournalsAsync(userId, request.OrganisationId)) throw new UnauthorizedAccessException("You cannot issue credit notes for this organisation.");
        var invoice = await db.SalesInvoices.Include(x => x.Lines).ThenInclude(x => x.ProductItem).SingleOrDefaultAsync(x => x.Id == request.SalesInvoiceId && x.OrganisationId == request.OrganisationId, ct) ?? throw new InvalidOperationException("Invoice not found.");
        var baseCurrency = await db.Organisations.AsNoTracking()
            .Where(x => x.Id == request.OrganisationId)
            .Select(x => x.BaseCurrency)
            .SingleAsync(ct);
        if (!string.Equals(invoice.Currency, baseCurrency, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Foreign-currency sales credits are not available until foreign settlement accounting is enabled.");
        }
        if (invoice.Status is InvoiceStatus.Draft or InvoiceStatus.Voided or InvoiceStatus.Credited) throw new InvalidOperationException("This invoice cannot be credited.");
        var available = invoice.Total - invoice.AmountPaid - invoice.AmountCredited; if (request.Amount <= 0 || request.Amount > available) throw new InvalidOperationException($"Credit must be between $0.01 and ${available:N2}.");
        if (string.IsNullOrWhiteSpace(request.Reason)) throw new InvalidOperationException("Enter a reason for the credit note.");
        var previouslyCreditedVat = await db.SalesCreditNotes
            .Where(x =>
                x.SalesInvoiceId == invoice.Id &&
                x.Status == SalesCreditNoteStatus.Posted &&
                !db.SalesCreditNoteReversals.Any(r =>
                    r.SalesCreditNoteId == x.Id &&
                    r.Status == SalesCreditNoteReversalStatus.Posted))
            .SumAsync(x => (decimal?)x.VatTotal, ct) ?? 0m;
        var remainingVat = Math.Max(0m, invoice.VatTotal - previouslyCreditedVat);
        var previouslyCreditedTst = await db.SalesCreditNotes
            .Where(x =>
                x.SalesInvoiceId == invoice.Id &&
                x.Status == SalesCreditNoteStatus.Posted &&
                !db.SalesCreditNoteReversals.Any(r =>
                    r.SalesCreditNoteId == x.Id &&
                    r.Status == SalesCreditNoteReversalStatus.Posted))
            .SumAsync(x => (decimal?)x.TourismServiceTaxTotal, ct) ?? 0m;
        var remainingTst = Math.Max(0m, invoice.TourismServiceTaxTotal - previouslyCreditedTst);
        var hasMixedVatRates = invoice.Lines
            .Where(x => x.GrossAmount > 0m)
            .Select(x => x.VatRate)
            .Distinct()
            .Skip(1)
            .Any();
        var isFullRemainingCredit = request.Amount == available;
        if (hasMixedVatRates && !isFullRemainingCredit && request.VatAmount is null)
        {
            throw new InvalidOperationException(
                "Enter the VAT adjustment for a partial credit against an invoice with mixed VAT rates.");
        }

        var ratio = request.Amount / invoice.Total;
        var tst = isFullRemainingCredit
            ? remainingTst
            : decimal.Round(invoice.TourismServiceTaxTotal * ratio, 2, MidpointRounding.AwayFromZero);
        var vat = request.VatAmount is decimal requestedVat
            ? decimal.Round(requestedVat, 2, MidpointRounding.AwayFromZero)
            : isFullRemainingCredit
                ? remainingVat
                : request.Amount - tst - decimal.Round(
                    invoice.Subtotal * ratio,
                    2,
                    MidpointRounding.AwayFromZero);
        if (vat < 0m || vat + tst > request.Amount || vat > remainingVat || tst > remainingTst)
        {
            throw new InvalidOperationException(
                $"The VAT adjustment must be between $0.00 and ${Math.Min(request.Amount, remainingVat):N2}.");
        }

        var net = request.Amount - vat - tst;
        var controls = await db.LedgerAccounts
    .Where(x =>
        x.OrganisationId == request.OrganisationId &&
        x.IsActive &&
        (x.Code == "1100" || x.Code == "2100" || x.Code == "2110"))
    .ToDictionaryAsync(
        x => x.Code,
        ct);

if (!controls.TryGetValue(
        "1100",
        out var receivables) ||
    receivables.Type != AccountType.Asset)
{
    throw new InvalidOperationException(
        "Accounts Receivable (1100) must be an active Asset account.");
}
        controls.TryGetValue("2110", out var tourismServiceTaxPayable);
        if (tst > 0m &&
            (tourismServiceTaxPayable is null || tourismServiceTaxPayable.Type != AccountType.Liability))
            throw new InvalidOperationException("Tourism Service Tax Payable (2110) must be an active Liability account.");

if (!controls.TryGetValue(
        "2100",
        out var vatPayable) ||
    vatPayable.Type != AccountType.Liability)
{
    throw new InvalidOperationException(
        "VAT Payable (2100) must be an active Liability account.");
}
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var sequence = (await db.SalesCreditNotes.Where(x => x.OrganisationId == request.OrganisationId).MaxAsync(x => (long?)x.SequenceNumber, ct) ?? 0) + 1; var number = $"CN-{sequence:D6}";
        var journalLines = invoice.Lines.GroupBy(x => new { x.RevenueAccountId, x.ProjectId, x.ProjectCostCodeId }).Select(x => new JournalLineInput(x.Key.RevenueAccountId, number, decimal.Round(x.Sum(y => y.NetAmount) * ratio, 2, MidpointRounding.AwayFromZero), 0, ProjectId: x.Key.ProjectId, ProjectCostCodeId: x.Key.ProjectCostCodeId)).ToList();
        var allocatedNet = journalLines.Sum(x => x.Debit); if (journalLines.Count > 0 && allocatedNet != net) journalLines[0] = journalLines[0] with { Debit = journalLines[0].Debit + net - allocatedNet };
        if (vat > 0)
{
    journalLines.Add(
        new(vatPayable.Id, number, vat, 0));
}
if (tst > 0)
{
    journalLines.Add(new(tourismServiceTaxPayable!.Id, number, tst, 0));
}

journalLines.Add(
    new(receivables.Id, number, 0, request.Amount));
        var issues = request.RestockTrackedItems ? await db.InventoryMovements.Where(x => x.OrganisationId == request.OrganisationId && x.Reference == invoice.InvoiceNumber && x.QuantityChange < 0).ToListAsync(ct) : [];
        foreach (var issue in issues)
{
    var item =
        invoice.Lines
            .Select(x => x.ProductItem)
            .First(x => x?.Id == issue.ProductItemId)!;

    if (item.InventoryAccountId is null ||
        item.CostAdjustmentAccountId is null)
    {
        throw new InvalidOperationException(
            $"Inventory accounts are missing for {item.Code}.");
    }

    var accountIds =
        new[]
        {
            item.InventoryAccountId.Value,
            item.CostAdjustmentAccountId.Value
        };

    var accounts =
        await db.LedgerAccounts
            .Where(x =>
                x.OrganisationId == request.OrganisationId &&
                x.IsActive &&
                accountIds.Contains(x.Id))
            .ToDictionaryAsync(
                x => x.Id,
                ct);

    if (!accounts.TryGetValue(
            item.InventoryAccountId.Value,
            out var inventoryAccount) ||
        inventoryAccount.Type != AccountType.Asset)
    {
        throw new InvalidOperationException(
            $"Inventory account for {item.Code} must be an active Asset account.");
    }

    if (!accounts.TryGetValue(
            item.CostAdjustmentAccountId.Value,
            out var costAccount) ||
        costAccount.Type != AccountType.Expense)
    {
        throw new InvalidOperationException(
            $"Cost adjustment account for {item.Code} must be an active Expense account.");
    }

    var value =
        decimal.Round(
            -issue.ValueChange * ratio,
            2,
            MidpointRounding.AwayFromZero);

    if (value > 0)
    {
        journalLines.Add(
            new(
                inventoryAccount.Id,
                $"Return {item.Code}",
                value,
                0));

        journalLines.Add(
            new(
                costAccount.Id,
                $"Reverse cost {item.Code}",
                0,
                value));
    }
}
        var journal = await posting.PostAsync(userId, new(request.OrganisationId, request.Date, number, $"Credit note for {invoice.InvoiceNumber}: {request.Reason.Trim()}", journalLines, invoice.BranchId, invoice.DivisionId), ct);
        var credit = new SalesCreditNote { OrganisationId = request.OrganisationId, SalesInvoiceId = invoice.Id, SequenceNumber = sequence, CreditNoteNumber = number, CreditDate = request.Date, Reason = request.Reason.Trim(), Currency = invoice.Currency, Subtotal = net, VatTotal = vat, TourismServiceTaxTotal = tst, Total = request.Amount, OriginalInvoiceVatAmount = invoice.VatTotal, AdjustedInvoiceVatAmount = Math.Max(0m, invoice.VatTotal - previouslyCreditedVat - vat), PostedJournalId = journal.Id, CreatedByUserId = userId };
        foreach (var issue in issues) { var item = invoice.Lines.Select(x => x.ProductItem).First(x => x?.Id == issue.ProductItemId)!; var quantity = decimal.Round(-issue.QuantityChange * ratio, 4, MidpointRounding.AwayFromZero); var value = decimal.Round(-issue.ValueChange * ratio, 2, MidpointRounding.AwayFromZero); item.QuantityOnHand += quantity; db.InventoryMovements.Add(new InventoryMovement { OrganisationId = request.OrganisationId, BranchId = invoice.BranchId!.Value, DivisionId = invoice.DivisionId!.Value, ProductItemId = item.Id, MovementDate = request.Date, Type = InventoryMovementType.SalesReturn, QuantityChange = quantity, UnitCost = issue.UnitCost, ValueChange = value, Reference = number, Note = $"Stock returned by credit of {invoice.InvoiceNumber}", PostedJournalId = journal.Id, PostedByUserId = userId }); }
        invoice.AmountCredited += request.Amount;

var remaining =
    invoice.Total -
    invoice.AmountPaid -
    invoice.AmountCredited;

invoice.Status =
    remaining <= 0
        ? InvoiceStatus.Credited
        : invoice.AmountPaid > 0 || invoice.AmountCredited > 0
            ? InvoiceStatus.PartPaid
            : InvoiceStatus.Posted;
        db.SalesCreditNotes.Add(credit); db.AuditEvents.Add(new AuditEvent { OrganisationId = request.OrganisationId, UserId = userId, EventType = "SalesCreditNotePosted", EntityType = nameof(SalesCreditNote), EntityId = credit.Id.ToString(), JsonData = JsonSerializer.Serialize(new { credit.CreditNoteNumber, invoice.InvoiceNumber, credit.Total, credit.VatTotal, credit.OriginalInvoiceVatAmount, credit.AdjustedInvoiceVatAmount, invoice.TaxDocumentComplianceVersion }) }); await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct); return credit;
    }

    public async Task<SalesCreditNoteReversal> ReverseAsync(
        string userId,
        Guid organisationId,
        Guid creditNoteId,
        DateOnly reversalDate,
        string reason,
        CancellationToken ct = default)
    {
        await RequireReversalAccessAsync(userId, organisationId);
        if (string.IsNullOrWhiteSpace(reason))
            throw new InvalidOperationException("Enter a reason for reversing the credit note.");
        if (await db.SalesCreditNoteReversals.AnyAsync(x => x.SalesCreditNoteId == creditNoteId, ct))
            throw new InvalidOperationException("This sales credit note has already been reversed.");

        var credit = await LoadCreditForReversalAsync(organisationId, creditNoteId, ct);
        var reversal = new SalesCreditNoteReversal
        {
            OrganisationId = organisationId,
            SalesCreditNoteId = credit.Id,
            SalesCreditNote = credit,
            ReversalDate = reversalDate,
            Reason = reason.Trim(),
            Status = SalesCreditNoteReversalStatus.Draft,
            CreatedByUserId = userId
        };
        return await PostReversalAccountingAsync(userId, credit, reversal, true, ct);
    }

    public async Task<SalesCreditNoteReversal> PostDraftReversalAsync(
        string userId,
        Guid organisationId,
        Guid reversalId,
        CancellationToken ct = default)
    {
        await RequireReversalAccessAsync(userId, organisationId);
        var reversal = await db.SalesCreditNoteReversals
            .Include(x => x.SalesCreditNote)
                .ThenInclude(x => x.SalesInvoice)
                    .ThenInclude(x => x.Lines)
                        .ThenInclude(x => x.ProductItem)
            .SingleOrDefaultAsync(x => x.Id == reversalId && x.OrganisationId == organisationId, ct)
            ?? throw new InvalidOperationException("Sales credit-note reversal not found.");
        if (reversal.Status == SalesCreditNoteReversalStatus.Posted)
            return reversal;
        return await PostReversalAccountingAsync(userId, reversal.SalesCreditNote, reversal, false, ct);
    }

    private async Task<SalesCreditNoteReversal> PostReversalAccountingAsync(
        string userId,
        SalesCreditNote credit,
        SalesCreditNoteReversal reversal,
        bool isNew,
        CancellationToken ct)
    {
        if (credit.Status != SalesCreditNoteStatus.Posted || credit.PostedJournalId is null)
            throw new InvalidOperationException("Only a posted sales credit note can be reversed.");

        var stockReturns = await db.InventoryMovements
            .Include(x => x.ProductItem)
            .Where(x =>
                x.OrganisationId == credit.OrganisationId &&
                x.PostedJournalId == credit.PostedJournalId &&
                x.Reference == credit.CreditNoteNumber &&
                x.Type == InventoryMovementType.SalesReturn)
            .ToListAsync(ct);
        foreach (var movement in stockReturns)
        {
            if (movement.ProductItem.QuantityOnHand < movement.QuantityChange)
                throw new InvalidOperationException($"Cannot reverse this sales credit note because {movement.ProductItem.Code} no longer has all returned units on hand.");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var original = await db.PostedJournals.AsNoTracking()
            .Include(x => x.Lines)
            .SingleAsync(x => x.Id == credit.PostedJournalId && x.OrganisationId == credit.OrganisationId, ct);
        var reference = $"REV-{credit.CreditNoteNumber}";
        var lines = original.Lines.Select(x => new JournalLineInput(
            x.LedgerAccountId,
            $"Reverse {credit.CreditNoteNumber}",
            x.Credit,
            x.Debit,
            x.BranchId,
            x.DivisionId,
            x.ProjectId,
            x.ProjectCostCodeId)).ToList();
        var journal = await posting.PostAsync(userId, new(
            credit.OrganisationId,
            reversal.ReversalDate,
            reference,
            $"Reverse sales credit note {credit.CreditNoteNumber}: {reversal.Reason}",
            lines), ct);

        foreach (var movement in stockReturns)
        {
            movement.ProductItem.QuantityOnHand -= movement.QuantityChange;
            db.InventoryMovements.Add(new InventoryMovement
            {
                OrganisationId = credit.OrganisationId,
                BranchId = movement.BranchId,
                DivisionId = movement.DivisionId,
                ProductItemId = movement.ProductItem.Id,
                MovementDate = reversal.ReversalDate,
                Type = InventoryMovementType.AdjustmentDecrease,
                QuantityChange = -movement.QuantityChange,
                UnitCost = movement.UnitCost,
                ValueChange = -movement.ValueChange,
                Reference = reference,
                Note = $"Stock removed by reversal of {credit.CreditNoteNumber}",
                PostedJournalId = journal.Id,
                PostedByUserId = userId
            });
        }

        var invoice = credit.SalesInvoice;
        invoice.AmountCredited -= credit.Total;
        if (invoice.AmountCredited < 0m)
            throw new InvalidOperationException("Credit note history is inconsistent and cannot be reversed.");
        var remaining = invoice.Total - invoice.AmountPaid - invoice.AmountCredited;
        invoice.Status = remaining <= 0m
            ? invoice.AmountCredited > 0m ? InvoiceStatus.Credited : InvoiceStatus.Paid
            : invoice.AmountPaid > 0m || invoice.AmountCredited > 0m ? InvoiceStatus.PartPaid : InvoiceStatus.Posted;

        reversal.PostedJournalId = journal.Id;
        reversal.Status = SalesCreditNoteReversalStatus.Posted;
        if (isNew)
            db.SalesCreditNoteReversals.Add(reversal);
        db.AuditEvents.Add(new AuditEvent
        {
            OrganisationId = credit.OrganisationId,
            UserId = userId,
            EventType = "SalesCreditNoteReversed",
            EntityType = nameof(SalesCreditNoteReversal),
            EntityId = reversal.Id.ToString(),
            JsonData = JsonSerializer.Serialize(new
            {
                credit.CreditNoteNumber,
                credit.Total,
                reversal.Reason,
                ReversalJournalId = journal.Id,
                StockMovements = stockReturns.Count
            })
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return reversal;
    }

    private async Task<SalesCreditNote> LoadCreditForReversalAsync(
        Guid organisationId,
        Guid creditNoteId,
        CancellationToken ct) =>
        await db.SalesCreditNotes
            .Include(x => x.SalesInvoice)
                .ThenInclude(x => x.Lines)
                    .ThenInclude(x => x.ProductItem)
            .SingleOrDefaultAsync(x => x.Id == creditNoteId && x.OrganisationId == organisationId, ct)
            ?? throw new InvalidOperationException("Sales credit note not found.");

    private async Task RequireReversalAccessAsync(string userId, Guid organisationId)
    {
        if (!await access.CanPostJournalsAsync(userId, organisationId))
            throw new UnauthorizedAccessException("You cannot reverse credit notes for this organisation.");
    }
}
