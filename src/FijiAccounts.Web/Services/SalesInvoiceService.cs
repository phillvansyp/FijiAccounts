using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using FijiAccounts.Domain.Accounting;
using FijiAccounts.Domain.Tax;
using FijiAccounts.Web.Data;

namespace FijiAccounts.Web.Services;

public sealed record SalesInvoiceLineRequest(
    string Description,
    decimal Quantity,
    decimal UnitPrice,
    VatTreatment VatTreatment,
    Guid RevenueAccountId,
    Guid? ProductItemId = null,
    string? CustomerPurchaseOrderNumber = null,
    Guid? ProjectId = null,
    Guid? ProjectCostCodeId = null,
    bool TourismServiceTaxApplies = false,
    DateOnly? TourismBookingDate = null);
public sealed record SalesInvoiceRequest(Guid OrganisationId, Guid CustomerId, DateOnly IssueDate, DateOnly DueDate, IReadOnlyList<SalesInvoiceLineRequest> Lines, Guid? BranchId = null, Guid? DivisionId = null, string? Currency = null, decimal? ExchangeRateToBase = null);

public sealed class SalesInvoiceService(ApplicationDbContext db, TenantAccessService access, JournalPostingService posting, EnterpriseStructureService structures, TransactionCurrencyService currencies)
{
    public async Task<SalesInvoice> CreateDraftAsync(string userId, SalesInvoiceRequest request, CancellationToken cancellationToken = default)
    {
        if (!await access.CanPostJournalsAsync(
                userId,
                request.OrganisationId))
        {
            throw new UnauthorizedAccessException(
                "You cannot create invoices for this organisation.");
        }
        var dimension = await structures.ResolveActiveDimensionAsync(
            request.OrganisationId,
            request.BranchId,
            request.DivisionId,
            cancellationToken);
        var organisation = await db.Organisations.SingleAsync(x => x.Id == request.OrganisationId, cancellationToken);
        var (currency, exchangeRateToBase) = await ResolveCurrencyAsync(organisation, request, cancellationToken);
        var lines = await PrepareLinesAsync(organisation, request, currency, exchangeRateToBase, cancellationToken);
        await ProjectCodingValidator.ValidateAsync(db, request.OrganisationId, dimension.BranchId,
            dimension.DivisionId, request.Lines.Select(x => new ProjectCoding(x.ProjectId, x.ProjectCostCodeId)),
            cancellationToken: cancellationToken);
        var sequence = (await db.SalesInvoices.Where(x => x.OrganisationId == request.OrganisationId).MaxAsync(x => (long?)x.SequenceNumber, cancellationToken) ?? 0) + 1;
        var invoice = new SalesInvoice { OrganisationId = request.OrganisationId, BranchId = dimension.BranchId, DivisionId = dimension.DivisionId, CustomerId = request.CustomerId, SequenceNumber = sequence, InvoiceNumber = $"DRAFT-{sequence:D6}", IssueDate = request.IssueDate, DueDate = request.DueDate, Currency = currency, ExchangeRateToBase = exchangeRateToBase, TransactionSubtotal = lines.Sum(x => x.TransactionNetAmount), TransactionVatTotal = lines.Sum(x => x.TransactionVatAmount), TransactionTourismServiceTaxTotal = lines.Sum(x => x.TransactionTourismServiceTaxAmount), TransactionTotal = lines.Sum(x => x.TransactionGrossAmount), Status = InvoiceStatus.Draft, Subtotal = lines.Sum(x => x.NetAmount), VatTotal = lines.Sum(x => x.VatAmount), TourismServiceTaxTotal = lines.Sum(x => x.TourismServiceTaxAmount), Total = lines.Sum(x => x.GrossAmount), CreatedByUserId = userId, Lines = lines };
        db.SalesInvoices.Add(invoice); db.AuditEvents.Add(new AuditEvent { OrganisationId = request.OrganisationId, EventType = "SalesInvoiceDraftCreated", EntityType = nameof(SalesInvoice), EntityId = invoice.Id.ToString(), UserId = userId, JsonData = JsonSerializer.Serialize(new { invoice.InvoiceNumber, invoice.Total, Lines = lines.Count }) }); await db.SaveChangesAsync(cancellationToken); return invoice;
    }

    public async Task<SalesInvoice> PostDraftAsync(
        string userId,
        Guid organisationId,
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        if (await db.FiscalisationConfigurations.AsNoTracking().AnyAsync(
                x => x.OrganisationId == organisationId && x.IsEnabled,
                cancellationToken))
        {
            throw new InvalidOperationException(
                "This organisation requires the fiscalisation posting workflow.");
        }

        return await PostDraftCoreAsync(userId, organisationId, invoiceId, cancellationToken);
    }

    internal async Task<SalesInvoice> PostAcceptedFiscalDraftAsync(
        string userId,
        Guid organisationId,
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        if (!await db.FiscalisationRecords.AsNoTracking().AnyAsync(
                x => x.OrganisationId == organisationId &&
                     x.SalesInvoiceId == invoiceId &&
                     x.Status == FiscalisationStatus.Accepted,
                cancellationToken))
        {
            throw new InvalidOperationException(
                "The invoice cannot be posted until its fiscal response is accepted.");
        }

        return await PostDraftCoreAsync(userId, organisationId, invoiceId, cancellationToken);
    }

    public async Task<SalesInvoice> ReserveFinalNumberAsync(
        string userId,
        Guid organisationId,
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        if (!await access.CanPostJournalsAsync(userId, organisationId))
        {
            throw new UnauthorizedAccessException(
                "You cannot prepare invoices for this organisation.");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var invoice = await db.SalesInvoices.Include(x => x.Lines)
            .SingleOrDefaultAsync(
                x => x.Id == invoiceId && x.OrganisationId == organisationId,
                cancellationToken)
            ?? throw new InvalidOperationException("Invoice not found.");
        if (!await db.BusinessParties.AnyAsync(x => x.Id == invoice.CustomerId &&
                x.OrganisationId == organisationId && x.TradingStatus == PartyTradingStatus.Active,
                cancellationToken))
            throw new InvalidOperationException("This customer is suspended or blacklisted. Reactivate them before posting an invoice.");
        if (invoice.Status != InvoiceStatus.Draft)
        {
            throw new InvalidOperationException("Only draft invoices can be prepared.");
        }
        if (!invoice.InvoiceNumber.StartsWith("DRAFT-", StringComparison.OrdinalIgnoreCase))
        {
            await transaction.CommitAsync(cancellationToken);
            return invoice;
        }

        var organisation = await db.Organisations.SingleAsync(
            x => x.Id == organisationId,
            cancellationToken);
        var customer = await db.BusinessParties.AsNoTracking().SingleAsync(
            x => x.Id == invoice.CustomerId && x.OrganisationId == organisationId,
            cancellationToken);
        invoice.InvoiceNumber = AllocateSalesInvoiceNumber(organisation);
        TaxDocumentCompliance.ApplySnapshot(invoice, organisation, customer);
        db.AuditEvents.Add(new AuditEvent
        {
            OrganisationId = organisationId,
            EventType = "FiscalInvoiceNumberReserved",
            EntityType = nameof(SalesInvoice),
            EntityId = invoice.Id.ToString(),
            UserId = userId,
            JsonData = JsonSerializer.Serialize(new { invoice.InvoiceNumber })
        });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return invoice;
    }

    private async Task<SalesInvoice> PostDraftCoreAsync(string userId, Guid organisationId, Guid invoiceId, CancellationToken cancellationToken = default)
    {
        if (!await access.CanPostJournalsAsync(userId, organisationId)) throw new UnauthorizedAccessException("You cannot post invoices for this organisation.");
        var invoice = await db.SalesInvoices.Include(x => x.Lines).ThenInclude(x => x.ProductItem).SingleOrDefaultAsync(x => x.Id == invoiceId && x.OrganisationId == organisationId, cancellationToken) ?? throw new InvalidOperationException("Invoice not found.");
        if (!await db.BusinessParties.AnyAsync(x => x.Id == invoice.CustomerId &&
                x.OrganisationId == organisationId && x.TradingStatus == PartyTradingStatus.Active,
                cancellationToken))
            throw new InvalidOperationException("This customer is suspended or blacklisted. Reactivate them before posting an invoice.");
        if (invoice.Status != InvoiceStatus.Draft) throw new InvalidOperationException("Only draft invoices can be posted.");
        if (invoice.Lines.Any(x => string.IsNullOrWhiteSpace(x.Description)))
        {
            throw new InvalidOperationException("Each invoice line needs a description before posting.");
        }
        if (invoice.TransactionTotal <= 0 || invoice.Total <= 0)
        {
            throw new InvalidOperationException("The invoice total must be greater than zero before posting.");
        }
        var controls = await db.LedgerAccounts
    .Where(x =>
        x.OrganisationId == organisationId &&
        x.IsActive &&
        (x.Code == "1100" || x.Code == "2100" || x.Code == "2110"))
    .ToDictionaryAsync(
        x => x.Code,
        cancellationToken);

if (!controls.TryGetValue("1100", out var receivables) ||
    receivables.Type != AccountType.Asset)
{
    throw new InvalidOperationException(
        "Accounts Receivable (1100) must be an active Asset account.");
}

if (!controls.TryGetValue("2100", out var vatPayable) ||
    vatPayable.Type != AccountType.Liability)
{
    throw new InvalidOperationException(
        "VAT Payable (2100) must be an active Liability account.");
}
        controls.TryGetValue("2110", out var tourismServiceTaxPayable);
        if (invoice.TourismServiceTaxTotal > 0 &&
            (tourismServiceTaxPayable is null || tourismServiceTaxPayable.Type != AccountType.Liability))
        {
            throw new InvalidOperationException(
                "Tourism Service Tax Payable (2110) must be an active Liability account.");
        }
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        var organisation =
            await db.Organisations.SingleAsync(
                x => x.Id == organisationId,
                cancellationToken);
        var customer = await db.BusinessParties.AsNoTracking().SingleAsync(
            x => x.Id == invoice.CustomerId && x.OrganisationId == organisationId,
            cancellationToken);

        TaxDocumentCompliance.ApplySnapshot(invoice, organisation, customer);

        if (invoice.InvoiceNumber.StartsWith("DRAFT-", StringComparison.OrdinalIgnoreCase))
        {
            invoice.InvoiceNumber = AllocateSalesInvoiceNumber(organisation);
        }
        var journalLines = new List<JournalLineInput> { new(receivables.Id, invoice.InvoiceNumber, invoice.Total, 0) };
        journalLines.AddRange(invoice.Lines.GroupBy(x => new { x.RevenueAccountId, x.ProjectId, x.ProjectCostCodeId }).Select(x => new JournalLineInput(x.Key.RevenueAccountId, invoice.InvoiceNumber, 0, x.Sum(y => y.NetAmount), ProjectId: x.Key.ProjectId, ProjectCostCodeId: x.Key.ProjectCostCodeId)));
        if (invoice.VatTotal > 0) journalLines.Add(new(vatPayable.Id, invoice.InvoiceNumber, 0, invoice.VatTotal));
        if (invoice.TourismServiceTaxTotal > 0) journalLines.Add(new(tourismServiceTaxPayable!.Id, invoice.InvoiceNumber, 0, invoice.TourismServiceTaxTotal));
        await AddInventorySaleLinesAsync(
    organisationId,
    invoice.Lines,
    journalLines,
    cancellationToken);
        var journal = await posting.PostAsync(userId, new(organisationId, invoice.IssueDate, invoice.InvoiceNumber, $"Sales invoice {invoice.InvoiceNumber}", journalLines, invoice.BranchId, invoice.DivisionId), cancellationToken);
        RecordSaleMovements(invoice, journal.Id, userId); invoice.Status = InvoiceStatus.Posted; invoice.PostedJournalId = journal.Id; db.AuditEvents.Add(new AuditEvent { OrganisationId = organisationId, EventType = "SalesInvoicePosted", EntityType = nameof(SalesInvoice), EntityId = invoice.Id.ToString(), UserId = userId, JsonData = JsonSerializer.Serialize(new { invoice.InvoiceNumber, invoice.Total, invoice.VatTotal, invoice.IsTaxInvoice, invoice.IsSimplifiedTaxInvoice, invoice.TaxDocumentComplianceVersion }) }); await db.SaveChangesAsync(cancellationToken); await transaction.CommitAsync(cancellationToken); return invoice;
    }

    public async Task<SalesInvoice> UpdateDraftAsync(string userId, Guid invoiceId, SalesInvoiceRequest request, CancellationToken cancellationToken = default)
    {
        if (!await access.CanPostJournalsAsync(userId, request.OrganisationId)) throw new UnauthorizedAccessException("You cannot edit invoices for this organisation.");
        var invoice = await db.SalesInvoices.Include(x => x.Lines).SingleOrDefaultAsync(x => x.Id == invoiceId && x.OrganisationId == request.OrganisationId, cancellationToken) ?? throw new InvalidOperationException("Invoice not found.");
        if (invoice.Status != InvoiceStatus.Draft) throw new InvalidOperationException("Only draft invoices can be edited.");
        if (await db.FiscalisationRecords.AsNoTracking().AnyAsync(
                x => x.SalesInvoiceId == invoiceId && x.OrganisationId == request.OrganisationId,
                cancellationToken))
        {
            throw new InvalidOperationException(
                "This draft is locked because fiscalisation preparation has started.");
        }
        var dimension = await structures.ResolveActiveDimensionAsync(request.OrganisationId, request.BranchId, request.DivisionId, cancellationToken);
        var organisation = await db.Organisations.SingleAsync(x => x.Id == request.OrganisationId, cancellationToken);
        var (currency, exchangeRateToBase) = await ResolveCurrencyAsync(organisation, request, cancellationToken);
        var lines = await PrepareLinesAsync(organisation, request, currency, exchangeRateToBase, cancellationToken);
        await ProjectCodingValidator.ValidateAsync(db, request.OrganisationId, dimension.BranchId,
            dimension.DivisionId, request.Lines.Select(x => new ProjectCoding(x.ProjectId, x.ProjectCostCodeId)),
            cancellationToken: cancellationToken);
        var existingLines =
    invoice.Lines.ToList();

db.SalesInvoiceLines.RemoveRange(existingLines);

foreach (var line in lines)
{
    line.SalesInvoiceId = invoice.Id;
    line.SalesInvoice = invoice;
    db.SalesInvoiceLines.Add(line);
}

invoice.CustomerId = request.CustomerId;
invoice.BranchId = dimension.BranchId;
invoice.DivisionId = dimension.DivisionId;
invoice.IssueDate = request.IssueDate;
invoice.DueDate = request.DueDate;
invoice.Currency = currency;
invoice.ExchangeRateToBase = exchangeRateToBase;
invoice.TransactionSubtotal = lines.Sum(x => x.TransactionNetAmount);
invoice.TransactionVatTotal = lines.Sum(x => x.TransactionVatAmount);
invoice.TransactionTourismServiceTaxTotal = lines.Sum(x => x.TransactionTourismServiceTaxAmount);
invoice.TransactionTotal = lines.Sum(x => x.TransactionGrossAmount);
invoice.Subtotal = lines.Sum(x => x.NetAmount);
invoice.VatTotal = lines.Sum(x => x.VatAmount);
invoice.TourismServiceTaxTotal = lines.Sum(x => x.TourismServiceTaxAmount);
invoice.Total = lines.Sum(x => x.GrossAmount);
        db.AuditEvents.Add(new AuditEvent { OrganisationId = request.OrganisationId, EventType = "SalesInvoiceDraftUpdated", EntityType = nameof(SalesInvoice), EntityId = invoice.Id.ToString(), UserId = userId, JsonData = JsonSerializer.Serialize(new { invoice.InvoiceNumber, invoice.Total, Lines = lines.Count }) }); await db.SaveChangesAsync(cancellationToken); return invoice;
    }

    internal async Task UpdatePostedAsync(string userId, SalesInvoice invoice, SalesInvoiceRequest request, CancellationToken ct)
    {
        if (await db.FiscalisationConfigurations.AsNoTracking().AnyAsync(x => x.OrganisationId == invoice.OrganisationId && x.IsEnabled, ct))
            throw new InvalidOperationException("This organisation requires the fiscal invoice correction workflow.");
        await db.Entry(invoice).Collection(x => x.Lines).Query().Include(x => x.ProductItem).LoadAsync(ct);
        await PostVoidCoreAsync(userId, invoice, new SalesInvoiceVoid { VoidDate = invoice.IssueDate, CreatedByUserId = userId }, ct, isEdit: true);
        db.InvoicesBeingCorrected.Add(invoice.Id);
        try
        {
            await CreateAndPostCoreAsync(userId, request, ct, false, invoice);
        }
        finally { db.InvoicesBeingCorrected.Remove(invoice.Id); }
    }

    public async Task<SalesInvoice> VoidAsync(string userId, Guid organisationId, Guid invoiceId, DateOnly voidDate, CancellationToken cancellationToken = default)
    {
        if (await db.FiscalisationConfigurations.AsNoTracking().AnyAsync(
                x => x.OrganisationId == organisationId && x.IsEnabled,
                cancellationToken))
            throw new InvalidOperationException("This organisation requires the fiscal invoice-void workflow.");
        if (!await access.CanPostJournalsAsync(userId, organisationId))
            throw new UnauthorizedAccessException("You cannot void invoices for this organisation.");
        var invoice = await db.SalesInvoices
            .Include(x => x.Lines).ThenInclude(x => x.ProductItem)
            .SingleOrDefaultAsync(x => x.Id == invoiceId && x.OrganisationId == organisationId, cancellationToken)
            ?? throw new InvalidOperationException("Invoice not found.");
        ValidateVoidable(invoice);
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken) : null;
        var invoiceVoid = new SalesInvoiceVoid
        {
            OrganisationId = organisationId,
            SalesInvoiceId = invoice.Id,
            VoidDate = voidDate,
            Status = SalesInvoiceVoidStatus.Draft,
            CreatedByUserId = userId
        };
        db.SalesInvoiceVoids.Add(invoiceVoid);
        await PostVoidCoreAsync(userId, invoice, invoiceVoid, cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return invoice;
    }

    public async Task<SalesInvoice> PostDraftVoidAsync(
        string userId,
        Guid organisationId,
        Guid invoiceVoidId,
        CancellationToken cancellationToken = default)
    {
        if (!await access.CanPostJournalsAsync(userId, organisationId))
            throw new UnauthorizedAccessException("You cannot void invoices for this organisation.");
        var invoiceVoid = await db.SalesInvoiceVoids
            .Include(x => x.SalesInvoice).ThenInclude(x => x.Lines).ThenInclude(x => x.ProductItem)
            .SingleOrDefaultAsync(x => x.Id == invoiceVoidId && x.OrganisationId == organisationId, cancellationToken)
            ?? throw new InvalidOperationException("Invoice-void draft not found.");
        if (invoiceVoid.Status == SalesInvoiceVoidStatus.Posted)
            return invoiceVoid.SalesInvoice;
        ValidateVoidable(invoiceVoid.SalesInvoice);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        await PostVoidCoreAsync(userId, invoiceVoid.SalesInvoice, invoiceVoid, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return invoiceVoid.SalesInvoice;
    }

    private async Task PostVoidCoreAsync(
        string userId,
        SalesInvoice invoice,
        SalesInvoiceVoid invoiceVoid,
        CancellationToken cancellationToken, bool isEdit = false)
    {
        var operation = isEdit ? "EDIT" : "VOID";
        var original = await db.PostedJournals.AsNoTracking().Include(x => x.Lines)
            .SingleAsync(x => x.Id == invoice.PostedJournalId && x.OrganisationId == invoice.OrganisationId, cancellationToken);
        var reversal = original.Lines.Select(x => new JournalLineInput(
            x.LedgerAccountId, $"{operation} {invoice.InvoiceNumber}", x.Credit, x.Debit,
            x.BranchId, x.DivisionId, x.ProjectId, x.ProjectCostCodeId)).ToList();
        var journal = await posting.PostAsync(userId, new(
            invoice.OrganisationId, invoiceVoid.VoidDate, $"{operation}-{invoice.InvoiceNumber}",
            $"{operation} sales invoice {invoice.InvoiceNumber}", reversal), cancellationToken);
        var issues = await db.InventoryMovements.Where(x =>
            x.OrganisationId == invoice.OrganisationId &&
            x.PostedJournalId == invoice.PostedJournalId && x.QuantityChange < 0).ToListAsync(cancellationToken);
        foreach (var issue in issues)
        {
            var item = invoice.Lines.Select(x => x.ProductItem).First(x => x?.Id == issue.ProductItemId)!;
            var quantity = -issue.QuantityChange;
            var restoredValue = InventoryValuation.MovementValue(item.QuantityOnHand, item.AverageCost) - issue.ValueChange;
            item.QuantityOnHand += quantity;
            item.AverageCost = decimal.Round(restoredValue / item.QuantityOnHand, 4, MidpointRounding.AwayFromZero);
            db.InventoryMovements.Add(new InventoryMovement
            {
                OrganisationId = invoice.OrganisationId,
                BranchId = issue.BranchId,
                DivisionId = issue.DivisionId,
                ProductItemId = item.Id,
                MovementDate = invoiceVoid.VoidDate,
                Type = InventoryMovementType.SalesReturn,
                QuantityChange = quantity,
                UnitCost = issue.UnitCost,
                ValueChange = -issue.ValueChange,
                Reference = $"{operation}-{invoice.InvoiceNumber}",
                Note = isEdit ? "Stock restored before invoice edit" : "Stock restored by invoice void",
                PostedJournalId = journal.Id,
                PostedByUserId = userId
            });
        }
        if (isEdit)
        {
            await db.SaveChangesAsync(cancellationToken);
            return;
        }
        invoiceVoid.Status = SalesInvoiceVoidStatus.Posted;
        invoiceVoid.PostedJournalId = journal.Id;
        invoice.Status = InvoiceStatus.Voided;
        db.AuditEvents.Add(new AuditEvent
        {
            OrganisationId = invoice.OrganisationId,
            EventType = "SalesInvoiceVoided",
            EntityType = nameof(SalesInvoice),
            EntityId = invoice.Id.ToString(),
            UserId = userId,
            JsonData = JsonSerializer.Serialize(new
            {
                invoice.InvoiceNumber,
                ReversalJournalId = journal.Id,
                invoiceVoid.VoidDate,
                StockReturns = issues.Count
            })
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    private static void ValidateVoidable(SalesInvoice invoice)
    {
        if (invoice.AmountPaid > 0 || invoice.AmountCredited > 0 ||
            invoice.Status is InvoiceStatus.Paid or InvoiceStatus.PartPaid or InvoiceStatus.Credited)
            throw new InvalidOperationException(
                "A paid or credited invoice cannot be voided. Reverse payments first; sales credits remain permanent audit records.");
        if (invoice.Status != InvoiceStatus.Posted || invoice.PostedJournalId is null)
            throw new InvalidOperationException("Only unpaid posted invoices can be voided.");
    }

    private async Task<List<SalesInvoiceLine>> PrepareLinesAsync(Organisation organisation, SalesInvoiceRequest request, string currency, decimal exchangeRateToBase, CancellationToken cancellationToken)
    {
        var jurisdiction = IslandJurisdictions.Get(organisation.CountryCode); if (!jurisdiction.TaxPackEnabled) throw new InvalidOperationException($"The {jurisdiction.CountryName} tax pack is not yet enabled. Transactions are locked until its rules have been verified.");
        if (request.DueDate < request.IssueDate || request.Lines.Count == 0) throw new InvalidOperationException("Enter valid invoice dates and at least one line.");
        if (!await db.BusinessParties.AnyAsync(x => x.Id == request.CustomerId && x.OrganisationId == request.OrganisationId && x.IsActive && x.TradingStatus == PartyTradingStatus.Active && (x.Type & PartyType.Customer) != 0, cancellationToken)) throw new InvalidOperationException("Select an active customer who is not suspended or blacklisted.");
        var accountIds = request.Lines.Select(x => x.RevenueAccountId).Distinct().ToArray(); if (await db.LedgerAccounts.CountAsync(x => x.OrganisationId == request.OrganisationId && x.IsActive && accountIds.Contains(x.Id) && x.Type == AccountType.Revenue, cancellationToken) != accountIds.Length) throw new InvalidOperationException("Every line must use an active revenue account.");
        var tstRegistered = await IsTourismServiceTaxRegisteredAsync(request.OrganisationId, cancellationToken);
        var schedule = IndirectTaxSchedules.For(organisation.CountryCode); return request.Lines.Select(x => { if (string.IsNullOrWhiteSpace(x.Description) || x.Quantity <= 0 || x.UnitPrice < 0) throw new InvalidOperationException("Each invoice line needs a description, positive quantity and non-negative price."); var tax = schedule.CalculateFromExclusive(new Money(x.Quantity * x.UnitPrice, currency).Round(), request.IssueDate, x.VatTreatment); return CreateLine(x, tax, exchangeRateToBase, organisation.CountryCode, tstRegistered, request.IssueDate); }).ToList();
    }

    internal Task<SalesInvoice> CreateAndPostAutomaticallyAsync(
        Guid organisationId,
        SalesInvoiceRequest request,
        CancellationToken cancellationToken = default)
    {
        return CreateAndPostCoreAsync(
            "system",
            request,
            cancellationToken,
            skipPermissionCheck: true);
    }

    public Task<SalesInvoice> CreateAndPostAsync(
        string userId,
        SalesInvoiceRequest request,
        CancellationToken cancellationToken = default) =>
        CreateAndPostCoreAsync(
            userId,
            request,
            cancellationToken,
            skipPermissionCheck: false);

    private async Task<SalesInvoice> CreateAndPostCoreAsync(
    string userId,
    SalesInvoiceRequest request,
    CancellationToken cancellationToken,
    bool skipPermissionCheck, SalesInvoice? existingInvoice = null)
    {
        if (!skipPermissionCheck &&
            !await access.CanPostJournalsAsync(
                userId,
                request.OrganisationId))
        {
            throw new UnauthorizedAccessException(
                "You cannot create invoices for this organisation.");
        }
        var dimension = await structures.ResolveActiveDimensionAsync(
            request.OrganisationId,
            request.BranchId,
            request.DivisionId,
            cancellationToken);
        var organisation = await db.Organisations.SingleAsync(x => x.Id == request.OrganisationId, cancellationToken);
        var (currency, exchangeRateToBase) = await ResolveCurrencyAsync(organisation, request, cancellationToken);
        await ProjectCodingValidator.ValidateAsync(db, request.OrganisationId, dimension.BranchId,
            dimension.DivisionId, request.Lines.Select(x => new ProjectCoding(x.ProjectId, x.ProjectCostCodeId)),
            cancellationToken: cancellationToken);
        var jurisdiction = IslandJurisdictions.Get(organisation.CountryCode);
        if (!jurisdiction.TaxPackEnabled) throw new InvalidOperationException($"The {jurisdiction.CountryName} tax pack is not yet enabled. Transactions are locked until its rules have been verified.");
        if (request.DueDate < request.IssueDate) throw new InvalidOperationException("The due date cannot be before the issue date.");
        if (request.Lines.Count == 0) throw new InvalidOperationException("An invoice needs at least one line.");
        if (!await db.BusinessParties.AnyAsync(x => x.Id == request.CustomerId && x.OrganisationId == request.OrganisationId && x.IsActive && x.TradingStatus == PartyTradingStatus.Active && (x.Type & PartyType.Customer) != 0, cancellationToken)) throw new InvalidOperationException("Select an active customer who is not suspended or blacklisted.");

        var revenueIds = request.Lines.Select(x => x.RevenueAccountId).Distinct().ToArray();
        var revenue = await db.LedgerAccounts.Where(x => x.OrganisationId == request.OrganisationId && x.IsActive && revenueIds.Contains(x.Id) && x.Type == AccountType.Revenue).ToDictionaryAsync(x => x.Id, cancellationToken);
        if (revenue.Count != revenueIds.Length) throw new InvalidOperationException("Every invoice line must use an active revenue account.");
        var controlAccounts = await db.LedgerAccounts
    .Where(x =>
        x.OrganisationId == request.OrganisationId &&
        x.IsActive &&
        (x.Code == "1100" || x.Code == "2100" || x.Code == "2110"))
    .ToDictionaryAsync(
        x => x.Code,
        cancellationToken);

if (!controlAccounts.TryGetValue(
        "1100",
        out var receivables) ||
    receivables.Type != AccountType.Asset)
{
    throw new InvalidOperationException(
        "Accounts Receivable (1100) must be an active Asset account.");
}

if (!controlAccounts.TryGetValue(
        "2100",
        out var vatPayable) ||
    vatPayable.Type != AccountType.Liability)
{
    throw new InvalidOperationException(
        "VAT Payable (2100) must be an active Liability account.");
}

        var tstRegistered = await IsTourismServiceTaxRegisteredAsync(request.OrganisationId, cancellationToken);
        var vatSchedule = IndirectTaxSchedules.For(organisation.CountryCode);
        var lines = request.Lines.Select(line =>
        {
            if (string.IsNullOrWhiteSpace(line.Description))
            {
                throw new InvalidOperationException("Each invoice line needs a description before posting.");
            }
            if (line.Quantity <= 0 || line.UnitPrice < 0) throw new InvalidOperationException("Invoice quantities must be positive and prices cannot be negative.");
            var net = new Money(line.Quantity * line.UnitPrice, currency).Round(); var tax = vatSchedule.CalculateFromExclusive(net, request.IssueDate, line.VatTreatment);
            return CreateLine(line, tax, exchangeRateToBase, organisation.CountryCode, tstRegistered, request.IssueDate);
        }).ToList();
        controlAccounts.TryGetValue("2110", out var tourismServiceTaxPayable);
        if (lines.Any(x => x.TourismServiceTaxAmount > 0) &&
            (tourismServiceTaxPayable is null || tourismServiceTaxPayable.Type != AccountType.Liability))
        {
            throw new InvalidOperationException(
                "Tourism Service Tax Payable (2110) must be an active Liability account.");
        }
        if (lines.Sum(x => x.TransactionGrossAmount) <= 0)
        {
            throw new InvalidOperationException("The invoice total must be greater than zero before posting.");
        }

        var productIds = lines.Where(x => x.ProductItemId != null).Select(x => x.ProductItemId!.Value).Distinct().ToArray();
        var products = await db.ProductItems.Where(x => x.OrganisationId == request.OrganisationId && productIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        foreach (var line in lines.Where(x => x.ProductItemId != null)) line.ProductItem = products.GetValueOrDefault(line.ProductItemId!.Value) ?? throw new InvalidOperationException("A selected catalogue item is unavailable.");

        await using var transaction =
            db.Database.CurrentTransaction is null
                ? await db.Database.BeginTransactionAsync(
                    IsolationLevel.Serializable,
                    cancellationToken)
                : null;

        await db.Entry(organisation)
            .ReloadAsync(cancellationToken);

        var sequence = existingInvoice?.SequenceNumber ?? ((await db.SalesInvoices.Where(x => x.OrganisationId == request.OrganisationId).MaxAsync(x => (long?)x.SequenceNumber, cancellationToken) ?? 0) + 1);

        var invoiceNumber =
            existingInvoice?.InvoiceNumber ?? AllocateSalesInvoiceNumber(organisation);

        var invoice = new SalesInvoice { OrganisationId = request.OrganisationId, BranchId = dimension.BranchId, DivisionId = dimension.DivisionId, CustomerId = request.CustomerId, SequenceNumber = sequence, InvoiceNumber = invoiceNumber, IssueDate = request.IssueDate, DueDate = request.DueDate, Currency = currency, ExchangeRateToBase = exchangeRateToBase, TransactionSubtotal = lines.Sum(x => x.TransactionNetAmount), TransactionVatTotal = lines.Sum(x => x.TransactionVatAmount), TransactionTourismServiceTaxTotal = lines.Sum(x => x.TransactionTourismServiceTaxAmount), TransactionTotal = lines.Sum(x => x.TransactionGrossAmount), Status = InvoiceStatus.Posted, Subtotal = lines.Sum(x => x.NetAmount), VatTotal = lines.Sum(x => x.VatAmount), TourismServiceTaxTotal = lines.Sum(x => x.TourismServiceTaxAmount), Total = lines.Sum(x => x.GrossAmount), CreatedByUserId = userId, Lines = lines };
        var customer = await db.BusinessParties.AsNoTracking().SingleAsync(
            x => x.Id == request.CustomerId && x.OrganisationId == request.OrganisationId,
            cancellationToken);
        TaxDocumentCompliance.ApplySnapshot(invoice, organisation, customer);
        if (existingInvoice is null) db.SalesInvoices.Add(invoice);
        else
        {
            invoice.Id = existingInvoice.Id;
            invoice.CreatedByUserId = existingInvoice.CreatedByUserId;
            invoice.CreatedAt = existingInvoice.CreatedAt;
            db.SalesInvoiceLines.RemoveRange(existingInvoice.Lines.ToList());
            db.Entry(existingInvoice).CurrentValues.SetValues(invoice);
            existingInvoice.Lines = lines;
            foreach (var line in lines)
            {
                line.SalesInvoiceId = existingInvoice.Id;
                line.SalesInvoice = existingInvoice;
                db.SalesInvoiceLines.Add(line);
            }
            invoice = existingInvoice;
        }
        await db.SaveChangesAsync(cancellationToken);

        var journalLines = new List<JournalLineInput> { new(receivables.Id, invoice.InvoiceNumber, invoice.Total, 0) };
        journalLines.AddRange(lines.GroupBy(x => new { x.RevenueAccountId, x.ProjectId, x.ProjectCostCodeId }).Select(x => new JournalLineInput(x.Key.RevenueAccountId, invoice.InvoiceNumber, 0, x.Sum(y => y.NetAmount), ProjectId: x.Key.ProjectId, ProjectCostCodeId: x.Key.ProjectCostCodeId)));
        if (invoice.VatTotal > 0) journalLines.Add(new(vatPayable.Id, invoice.InvoiceNumber, 0, invoice.VatTotal));
        if (invoice.TourismServiceTaxTotal > 0) journalLines.Add(new(tourismServiceTaxPayable!.Id, invoice.InvoiceNumber, 0, invoice.TourismServiceTaxTotal));
        await AddInventorySaleLinesAsync(
    request.OrganisationId,
    lines,
    journalLines,
    cancellationToken);
        var journal =
            skipPermissionCheck
                ? await posting.PostAutomaticallyAsync(
                    new JournalPostRequest(
                        request.OrganisationId,
                        request.IssueDate,
                        invoice.InvoiceNumber,
                        $"Sales invoice {invoice.InvoiceNumber}",
                        journalLines,
                        dimension.BranchId,
                        dimension.DivisionId),
                    cancellationToken)
                : await posting.PostAsync(
                    userId,
                    new JournalPostRequest(
                        request.OrganisationId,
                        request.IssueDate,
                        invoice.InvoiceNumber,
                        $"Sales invoice {invoice.InvoiceNumber}",
                        journalLines,
                        dimension.BranchId,
                        dimension.DivisionId),
                    cancellationToken);
        RecordSaleMovements(invoice, journal.Id, userId); invoice.PostedJournalId = journal.Id;
        db.AuditEvents.Add(new AuditEvent { OrganisationId = request.OrganisationId, EventType = "SalesInvoicePosted", EntityType = nameof(SalesInvoice), EntityId = invoice.Id.ToString(), UserId = userId, JsonData = JsonSerializer.Serialize(new { invoice.InvoiceNumber, invoice.Currency, invoice.ExchangeRateToBase, invoice.TransactionTotal, invoice.Total, invoice.VatTotal, invoice.IsTaxInvoice, invoice.IsSimplifiedTaxInvoice, invoice.TaxDocumentComplianceVersion }) });
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return invoice;
    }

    private async Task<(string Currency, decimal ExchangeRateToBase)> ResolveCurrencyAsync(
        Organisation organisation,
        SalesInvoiceRequest request,
        CancellationToken cancellationToken)
    {
        var currency = TransactionCurrencyService.NormalizeCode(
            request.Currency ?? organisation.BaseCurrency);
        await currencies.RequireEnabledForOrganisationAsync(
            organisation.Id,
            currency,
            cancellationToken);
        if (string.Equals(currency, organisation.BaseCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return (currency, 1m);
        }

        var rate = request.ExchangeRateToBase is > 0
            ? request.ExchangeRateToBase.Value
            : await currencies.FindRateForOrganisationAsync(
                organisation.Id,
                currency,
                request.IssueDate,
                cancellationToken) ?? 0m;
        if (rate <= 0)
        {
            throw new InvalidOperationException(
                $"Add an exchange rate for {currency} on or before {request.IssueDate:dd MMM yyyy}.");
        }
        return (currency, rate);
    }

    private static SalesInvoiceLine CreateLine(
        SalesInvoiceLineRequest line,
        VatResult tax,
        decimal exchangeRateToBase,
        string countryCode,
        bool tourismServiceTaxRegistered,
        DateOnly invoiceDate)
    {
        decimal transactionTst = 0m;
        if (line.TourismServiceTaxApplies)
        {
            if (!countryCode.Equals("FJ", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Tourism Service Tax can only be applied by a Fiji organisation.");
            if (!tourismServiceTaxRegistered)
                throw new InvalidOperationException("Confirm the organisation's FRCS Tourism Service Tax registration before applying TST.");
            if (line.TourismBookingDate is null)
                throw new InvalidOperationException("Enter the tourism booking date before applying TST.");
            var result = FijiTourismServiceTax.Calculate(
                tax.Exclusive,
                line.TourismBookingDate.Value,
                invoiceDate,
                line.VatTreatment);
            transactionTst = result.TourismServiceTax.Amount;
        }

        return new()
        {
            Description = line.Description.Trim(),
            CustomerPurchaseOrderNumber = string.IsNullOrWhiteSpace(line.CustomerPurchaseOrderNumber)
                ? null
                : line.CustomerPurchaseOrderNumber.Trim(),
            Quantity = line.Quantity,
            TransactionUnitPrice = line.UnitPrice,
            TransactionNetAmount = tax.Exclusive.Amount,
            TransactionVatAmount = tax.Vat.Amount,
            TransactionTourismServiceTaxAmount = transactionTst,
            TransactionGrossAmount = tax.Inclusive.Amount + transactionTst,
            UnitPrice = decimal.Round(line.UnitPrice * exchangeRateToBase, 4, MidpointRounding.AwayFromZero),
            NetAmount = decimal.Round(tax.Exclusive.Amount * exchangeRateToBase, 2, MidpointRounding.AwayFromZero),
            VatAmount = decimal.Round(tax.Vat.Amount * exchangeRateToBase, 2, MidpointRounding.AwayFromZero),
            TourismServiceTaxAmount = decimal.Round(transactionTst * exchangeRateToBase, 2, MidpointRounding.AwayFromZero),
            GrossAmount = decimal.Round((tax.Inclusive.Amount + transactionTst) * exchangeRateToBase, 2, MidpointRounding.AwayFromZero),
            VatTreatment = line.VatTreatment,
            VatRate = tax.Rate,
            TourismServiceTaxApplies = line.TourismServiceTaxApplies,
            TourismBookingDate = line.TourismBookingDate,
            TourismServiceTaxRate = line.TourismServiceTaxApplies ? FijiTourismServiceTax.Rate : 0m,
            RevenueAccountId = line.RevenueAccountId,
            ProductItemId = line.ProductItemId,
            ProjectId = line.ProjectId,
            ProjectCostCodeId = line.ProjectCostCodeId
        };
    }

    private async Task<bool> IsTourismServiceTaxRegisteredAsync(
        Guid organisationId,
        CancellationToken cancellationToken) =>
        await db.FiscalisationConfigurations.AsNoTracking().AnyAsync(
            x => x.OrganisationId == organisationId && x.TourismServiceTaxRegistered,
            cancellationToken);

    private async Task AddInventorySaleLinesAsync(
    Guid organisationId,
    IEnumerable<SalesInvoiceLine> lines,
    List<JournalLineInput> journalLines,
    CancellationToken ct)
{
    foreach (var group in lines
        .Where(x => x.ProductItem?.Kind == ProductKind.TrackedItem)
        .GroupBy(x => new { Product = x.ProductItem!, x.ProjectId, x.ProjectCostCodeId }))
    {
        var item = group.Key.Product;
        var quantity = group.Sum(x => x.Quantity);

        if (quantity > item.QuantityOnHand)
        {
            throw new InvalidOperationException(
                $"Insufficient stock for {item.Code}. {item.QuantityOnHand:N4} is available.");
        }

        if (item.InventoryAccountId is null ||
            item.CostAdjustmentAccountId is null)
        {
            throw new InvalidOperationException(
                $"Set opening stock and inventory accounts for {item.Code} before selling it.");
        }

        Guid[] accountIds =
            [
                item.InventoryAccountId.Value,
                item.CostAdjustmentAccountId.Value
            ];

        var accounts =
            await db.LedgerAccounts
                .Where(x =>
                    x.OrganisationId == organisationId &&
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
            InventoryValuation.MovementValue(
                quantity,
                item.AverageCost);

        if (value > 0)
        {
            journalLines.Add(
                new(
                    costAccount.Id,
                    $"Cost of {item.Code}",
                    value,
                    0,
                    ProjectId: group.Key.ProjectId,
                    ProjectCostCodeId: group.Key.ProjectCostCodeId));

            journalLines.Add(
                new(
                    inventoryAccount.Id,
                    $"Stock issued {item.Code}",
                    0,
                    value,
                    ProjectId: group.Key.ProjectId,
                    ProjectCostCodeId: group.Key.ProjectCostCodeId));
        }
    }
}

    private static string AllocateSalesInvoiceNumber(
        Organisation organisation)
    {
        if (organisation.NextSalesInvoiceNumber < 1)
        {
            throw new InvalidOperationException(
                "The next sales invoice number must be at least 1.");
        }

        var invoiceNumber =
            $"{organisation.SalesInvoicePrefix}{organisation.NextSalesInvoiceNumber:D6}";

        organisation.NextSalesInvoiceNumber++;

        return invoiceNumber;
    }

    private void RecordSaleMovements(SalesInvoice invoice, Guid journalId, string userId)
    {
        foreach (var group in invoice.Lines.Where(x => x.ProductItem?.Kind == ProductKind.TrackedItem).GroupBy(x => x.ProductItem!))
        {
            var item = group.Key; var quantity = group.Sum(x => x.Quantity); var value = InventoryValuation.MovementValue(quantity, item.AverageCost); item.QuantityOnHand -= quantity;
            db.InventoryMovements.Add(new InventoryMovement { OrganisationId = invoice.OrganisationId, BranchId = invoice.BranchId!.Value, DivisionId = invoice.DivisionId!.Value, ProductItemId = item.Id, MovementDate = invoice.IssueDate, Type = InventoryMovementType.AdjustmentDecrease, QuantityChange = -quantity, UnitCost = item.AverageCost, ValueChange = -value, Reference = invoice.InvoiceNumber, Note = "Automatic stock issue from sales invoice", PostedJournalId = journalId, PostedByUserId = userId });
        }
    }
}
