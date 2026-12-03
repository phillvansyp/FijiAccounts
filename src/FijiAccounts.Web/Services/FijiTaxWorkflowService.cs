using System.Security.Cryptography;
using System.Text.Json;
using FijiAccounts.Domain.Accounting;
using FijiAccounts.Domain.Tax;
using FijiAccounts.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace FijiAccounts.Web.Services;

public sealed record FijiTaxScheduleLineRequest(
    FijiTaxScheduleLineKind Kind,
    DateOnly TransactionDate,
    string Description,
    decimal GrossAmount,
    decimal TaxableAmount = 0m,
    decimal Rate = 0m,
    bool IsExempt = false,
    string? CounterpartyName = null,
    string? CounterpartyTin = null,
    string? Reference = null,
    decimal CostBase = 0m,
    decimal DisposalCosts = 0m,
    decimal TaxAmount = 0m);

public sealed record FijiTaxRuleReadiness(
    FijiTaxType TaxType,
    string RuleVersion,
    bool IsPractitionerApproved,
    string? ReviewReference);

public sealed class FijiTaxWorkflowService(
    ApplicationDbContext db,
    TenantAccessService access)
{
    public async Task<List<FijiTaxFiling>> ListAsync(
        string userId,
        Guid organisationId,
        CancellationToken cancellationToken = default)
    {
        await EnsureViewAsync(userId, organisationId);
        return await db.FijiTaxFilings.AsNoTracking()
            .Where(x => x.OrganisationId == organisationId)
            .OrderByDescending(x => x.PeriodEnd)
            .ThenBy(x => x.TaxType)
            .ToListAsync(cancellationToken);
    }

    public async Task<FijiTaxFiling> GetAsync(
        string userId,
        Guid organisationId,
        Guid filingId,
        CancellationToken cancellationToken = default)
    {
        await EnsureViewAsync(userId, organisationId);
        return await db.FijiTaxFilings.AsNoTracking()
            .Include(x => x.ScheduleLines)
            .Include(x => x.RuleApproval)
            .SingleOrDefaultAsync(
                x => x.Id == filingId && x.OrganisationId == organisationId,
                cancellationToken)
            ?? throw new InvalidOperationException("Fiji tax filing not found.");
    }

    public async Task<List<FijiTaxRuleReadiness>> GetRuleReadinessAsync(
        string userId,
        Guid organisationId,
        DateOnly onDate,
        CancellationToken cancellationToken = default)
    {
        await EnsureViewAsync(userId, organisationId);
        var approvals = await db.FijiTaxRuleApprovals.AsNoTracking()
            .Where(x => x.OrganisationId == organisationId && x.RevokedAt == null)
            .ToListAsync(cancellationToken);
        return FijiTaxRuleCatalog.Current.Select(rule =>
        {
            var approved = approvals.FirstOrDefault(x =>
                x.TaxType == rule.TaxType && x.RuleVersion == rule.Version &&
                x.EffectiveFrom <= onDate && (x.EffectiveTo == null || x.EffectiveTo >= onDate));
            return new FijiTaxRuleReadiness(
                rule.TaxType,
                rule.Version,
                approved is not null,
                approved?.ReviewReference);
        }).ToList();
    }

    public async Task<FijiTaxRuleApproval> ApproveRuleAsync(
        string practitionerUserId,
        Guid organisationId,
        FijiTaxType taxType,
        DateOnly onDate,
        string reviewReference,
        CancellationToken cancellationToken = default)
    {
        await EnsureFijiAsync(organisationId, cancellationToken);
        await EnsurePractitionerAsync(practitionerUserId, organisationId, cancellationToken);
        var reference = Required(reviewReference, 120, "review reference");
        var rule = FijiTaxRuleCatalog.Get(taxType, onDate);
        var existing = await db.FijiTaxRuleApprovals.SingleOrDefaultAsync(x =>
            x.OrganisationId == organisationId && x.TaxType == taxType &&
            x.RuleVersion == rule.Version && x.RevokedAt == null,
            cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var approval = new FijiTaxRuleApproval
        {
            OrganisationId = organisationId,
            TaxType = taxType,
            RuleVersion = rule.Version,
            EffectiveFrom = rule.EffectiveFrom,
            EffectiveTo = rule.EffectiveTo,
            ParametersJson = rule.ParametersJson,
            SourceUrlsJson = rule.SourceUrlsJson,
            ReviewedByUserId = practitionerUserId,
            ReviewReference = reference
        };
        db.FijiTaxRuleApprovals.Add(approval);
        AddAudit(organisationId, practitionerUserId, "FijiTaxRuleApproved", approval.Id,
            new { taxType, rule.Version, Reference = reference });
        await db.SaveChangesAsync(cancellationToken);
        return approval;
    }

    public async Task<FijiTaxFiling> CreateDraftAsync(
        string userId,
        Guid organisationId,
        FijiTaxType taxType,
        DateOnly periodStart,
        DateOnly periodEnd,
        DateOnly? dueDate = null,
        CancellationToken cancellationToken = default)
    {
        await EnsurePrepareAsync(userId, organisationId, cancellationToken);
        if (periodStart > periodEnd)
        {
            throw new InvalidOperationException("The tax period start date cannot be after its end date.");
        }
        if (taxType == FijiTaxType.FringeBenefitsTax &&
            (periodStart.Day != 1 || periodStart.Month is not (1 or 4 or 7 or 10) ||
             periodEnd != periodStart.AddMonths(3).AddDays(-1)))
        {
            throw new InvalidOperationException("FBT filings must cover a complete calendar quarter.");
        }

        var exists = await db.FijiTaxFilings.AnyAsync(x =>
            x.OrganisationId == organisationId && x.TaxType == taxType &&
            x.PeriodStart == periodStart && x.PeriodEnd == periodEnd,
            cancellationToken);
        if (exists)
        {
            throw new InvalidOperationException("A Fiji tax filing already exists for this type and period.");
        }

        var filing = new FijiTaxFiling
        {
            OrganisationId = organisationId,
            TaxType = taxType,
            PeriodStart = periodStart,
            PeriodEnd = periodEnd,
            DueDate = dueDate ?? DefaultDueDate(taxType, periodEnd),
            CreatedByUserId = userId
        };
        db.FijiTaxFilings.Add(filing);
        AddAudit(organisationId, userId, "FijiTaxFilingCreated", filing.Id,
            new { taxType, periodStart, periodEnd, filing.DueDate });
        await db.SaveChangesAsync(cancellationToken);
        return filing;
    }

    public async Task<FijiTaxScheduleLine> AddManualLineAsync(
        string userId,
        Guid organisationId,
        Guid filingId,
        FijiTaxScheduleLineRequest request,
        CancellationToken cancellationToken = default)
    {
        await EnsurePrepareAsync(userId, organisationId, cancellationToken);
        var filing = await LoadForChangeAsync(organisationId, filingId, cancellationToken);
        EnsureEditable(filing);
        if (request.TransactionDate < filing.PeriodStart || request.TransactionDate > filing.PeriodEnd)
        {
            throw new InvalidOperationException("The schedule date must fall within the filing period.");
        }
        if (request.Rate < 0m || request.Rate > 1m)
        {
            throw new InvalidOperationException("The schedule rate must be between 0% and 100%.");
        }
        if (request.GrossAmount < 0m && request.Kind != FijiTaxScheduleLineKind.TaxAdjustment)
        {
            throw new InvalidOperationException("The schedule amount cannot be negative.");
        }
        if (request.TaxAmount < 0m)
        {
            throw new InvalidOperationException("The tax credit amount cannot be negative.");
        }
        if (!AllowedManualKinds(filing.TaxType).Contains(request.Kind))
        {
            throw new InvalidOperationException(
                $"{request.Kind} is not valid evidence for a {filing.TaxType} filing.");
        }

        var line = new FijiTaxScheduleLine
        {
            Kind = request.Kind,
            TransactionDate = request.TransactionDate,
            Description = Required(request.Description, 500, "description"),
            CounterpartyName = Trim(request.CounterpartyName, 160),
            CounterpartyTin = Trim(request.CounterpartyTin, 32),
            Reference = Trim(request.Reference, 160),
            GrossAmount = Round(request.GrossAmount),
            TaxableAmount = Round(request.TaxableAmount),
            TaxAmount = Round(request.TaxAmount),
            Rate = request.Rate,
            IsExempt = request.IsExempt,
            IsManual = true,
            MetadataJson = JsonSerializer.Serialize(new
            {
                CostBase = Round(request.CostBase),
                DisposalCosts = Round(request.DisposalCosts)
            })
        };
        filing.ScheduleLines.Add(line);
        AddAudit(organisationId, userId, "FijiTaxScheduleLineAdded", filing.Id,
            new { ScheduleLineId = line.Id, filing.TaxType, line.Kind, line.TransactionDate,
                line.GrossAmount, line.IsExempt });
        await db.SaveChangesAsync(cancellationToken);
        return line;
    }

    public async Task RemoveManualLineAsync(
        string userId,
        Guid organisationId,
        Guid filingId,
        Guid scheduleLineId,
        CancellationToken cancellationToken = default)
    {
        await EnsurePrepareAsync(userId, organisationId, cancellationToken);
        var filing = await LoadForChangeAsync(organisationId, filingId, cancellationToken);
        EnsureEditable(filing);
        var line = filing.ScheduleLines.SingleOrDefault(x => x.Id == scheduleLineId && x.IsManual)
            ?? throw new InvalidOperationException("The editable Fiji tax schedule line was not found.");
        db.FijiTaxScheduleLines.Remove(line);
        AddAudit(organisationId, userId, "FijiTaxScheduleLineRemoved", filing.Id,
            new { ScheduleLineId = line.Id, filing.TaxType, line.Kind, line.TransactionDate,
                line.GrossAmount });
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<FijiTaxFiling> PrepareAsync(
        string userId,
        Guid organisationId,
        Guid filingId,
        CancellationToken cancellationToken = default)
    {
        await EnsurePrepareAsync(userId, organisationId, cancellationToken);
        var filing = await LoadForChangeAsync(organisationId, filingId, cancellationToken);
        EnsureEditable(filing);
        var rule = FijiTaxRuleCatalog.Get(filing.TaxType, filing.PeriodEnd);
        var approval = await db.FijiTaxRuleApprovals.SingleOrDefaultAsync(x =>
            x.OrganisationId == organisationId && x.TaxType == filing.TaxType &&
            x.RuleVersion == rule.Version && x.RevokedAt == null &&
            x.EffectiveFrom <= filing.PeriodStart &&
            (x.EffectiveTo == null || x.EffectiveTo >= filing.PeriodEnd), cancellationToken)
            ?? throw new InvalidOperationException(
                $"A practitioner must approve rule pack {rule.Version} before this calculation can be prepared.");

        db.FijiTaxScheduleLines.RemoveRange(filing.ScheduleLines.Where(x => !x.IsManual));
        filing.ScheduleLines.RemoveAll(x => !x.IsManual);
        var calculation = await CalculateAsync(filing, rule, cancellationToken);
        filing.GrossAmount = calculation.GrossAmount;
        filing.TaxableAmount = calculation.TaxableAmount;
        filing.TaxAmount = calculation.TaxAmount;
        filing.CreditsAmount = calculation.CreditsAmount;
        filing.NetAmount = calculation.NetAmount;
        filing.CalculationJson = JsonSerializer.Serialize(new
        {
            calculation.GrossAmount,
            calculation.TaxableAmount,
            calculation.TaxAmount,
            calculation.CreditsAmount,
            calculation.NetAmount,
            ScheduleLineCount = filing.ScheduleLines.Count,
            ExternalSubmissionEnabled = false
        });
        filing.SourceSha256 = Hash(filing);
        filing.RuleApprovalId = approval.Id;
        filing.RuleVersion = rule.Version;
        filing.PreparedAt = DateTimeOffset.UtcNow;
        filing.PreparedByUserId = userId;
        filing.Status = FijiTaxFilingStatus.AwaitingPractitionerReview;
        filing.ReviewedAt = null;
        filing.ReviewedByUserId = null;
        filing.ReviewReference = null;
        filing.ReviewNotes = null;
        AddAudit(organisationId, userId, "FijiTaxFilingPrepared", filing.Id,
            new { filing.TaxType, filing.RuleVersion, filing.SourceSha256, filing.NetAmount });
        await db.SaveChangesAsync(cancellationToken);
        return filing;
    }

    public async Task<FijiTaxFiling> ReviewAsync(
        string practitionerUserId,
        Guid organisationId,
        Guid filingId,
        bool approve,
        string referenceOrNotes,
        CancellationToken cancellationToken = default)
    {
        await EnsurePractitionerAsync(practitionerUserId, organisationId, cancellationToken);
        var filing = await LoadForChangeAsync(organisationId, filingId, cancellationToken);
        if (filing.Status != FijiTaxFilingStatus.AwaitingPractitionerReview)
        {
            throw new InvalidOperationException("Only a prepared filing can be practitioner reviewed.");
        }
        var text = Required(referenceOrNotes, approve ? 120 : 1000,
            approve ? "review reference" : "review notes");
        filing.ReviewedAt = DateTimeOffset.UtcNow;
        filing.ReviewedByUserId = practitionerUserId;
        filing.Status = approve
            ? FijiTaxFilingStatus.PractitionerApproved
            : FijiTaxFilingStatus.ChangesRequested;
        filing.ReviewReference = approve ? text : null;
        filing.ReviewNotes = approve ? null : text;
        AddAudit(organisationId, practitionerUserId,
            approve ? "FijiTaxFilingApproved" : "FijiTaxFilingChangesRequested",
            filing.Id, new { filing.SourceSha256, Text = text });
        await db.SaveChangesAsync(cancellationToken);
        return filing;
    }

    public async Task<FijiTaxFiling> MarkReadyAsync(
        string userId, Guid organisationId, Guid filingId,
        CancellationToken cancellationToken = default)
    {
        await EnsurePrepareAsync(userId, organisationId, cancellationToken);
        var filing = await LoadForChangeAsync(organisationId, filingId, cancellationToken);
        if (filing.Status != FijiTaxFilingStatus.PractitionerApproved)
        {
            throw new InvalidOperationException("Practitioner approval is required before external handover.");
        }
        filing.Status = FijiTaxFilingStatus.ReadyForExternalFiling;
        filing.ReadyAt = DateTimeOffset.UtcNow;
        filing.ReadyByUserId = userId;
        AddAudit(organisationId, userId, "FijiTaxFilingReadyForExternalHandover", filing.Id,
            new { ExternalSubmissionEnabled = false });
        await db.SaveChangesAsync(cancellationToken);
        return filing;
    }

    public async Task<FijiTaxFiling> RecordFiledExternallyAsync(
        string userId, Guid organisationId, Guid filingId, string externalReference,
        CancellationToken cancellationToken = default)
    {
        await EnsurePrepareAsync(userId, organisationId, cancellationToken);
        var filing = await LoadForChangeAsync(organisationId, filingId, cancellationToken);
        if (filing.Status != FijiTaxFilingStatus.ReadyForExternalFiling)
        {
            throw new InvalidOperationException("Only a ready filing can be recorded as filed externally.");
        }
        filing.Status = FijiTaxFilingStatus.FiledExternally;
        filing.FiledExternallyAt = DateTimeOffset.UtcNow;
        filing.FiledExternallyByUserId = userId;
        filing.ExternalFilingReference = Required(externalReference, 160, "external filing reference");
        AddAudit(organisationId, userId, "FijiTaxFilingRecordedExternal", filing.Id,
            new { filing.ExternalFilingReference, SubmittedByAccountIsland = false });
        await db.SaveChangesAsync(cancellationToken);
        return filing;
    }

    public async Task<FijiTaxFiling> RecordPaidExternallyAsync(
        string userId, Guid organisationId, Guid filingId, string paymentReference,
        CancellationToken cancellationToken = default)
    {
        await EnsurePrepareAsync(userId, organisationId, cancellationToken);
        var filing = await LoadForChangeAsync(organisationId, filingId, cancellationToken);
        if (filing.Status != FijiTaxFilingStatus.FiledExternally)
        {
            throw new InvalidOperationException("Record external filing before recording payment.");
        }
        filing.Status = FijiTaxFilingStatus.PaidExternally;
        filing.PaidExternallyAt = DateTimeOffset.UtcNow;
        filing.PaidExternallyByUserId = userId;
        filing.ExternalPaymentReference = Required(paymentReference, 160, "external payment reference");
        AddAudit(organisationId, userId, "FijiTaxPaymentRecordedExternal", filing.Id,
            new { filing.ExternalPaymentReference, PaidByAccountIsland = false });
        await db.SaveChangesAsync(cancellationToken);
        return filing;
    }

    private async Task<FijiTaxCalculation> CalculateAsync(
        FijiTaxFiling filing,
        FijiTaxRuleDescriptor rule,
        CancellationToken cancellationToken)
    {
        return filing.TaxType switch
        {
            FijiTaxType.CorporateIncomeTax =>
                await CorporateAsync(filing, rule.Rate!.Value, cancellationToken),
            FijiTaxType.FringeBenefitsTax => Fbt(filing, rule.Rate!.Value),
            FijiTaxType.ProvisionalTax => Flat(filing, rule.Rate!.Value),
            FijiTaxType.VatForm5InputSchedule =>
                await VatForm5Async(filing, cancellationToken),
            FijiTaxType.PayeFnpfFnuHandover =>
                await PayrollAsync(filing, cancellationToken),
            FijiTaxType.ResidentInterestWithholdingTax => Flat(filing, rule.Rate!.Value),
            FijiTaxType.WithholdingTax => VariableRate(filing),
            FijiTaxType.CapitalGainsTax => Cgt(filing, rule.Rate!.Value),
            FijiTaxType.ConditionalLevy => VariableRate(filing),
            FijiTaxType.TourismServiceTax =>
                await TourismServiceTaxAsync(filing, rule.Rate!.Value, cancellationToken),
            _ => throw new ArgumentOutOfRangeException()
        };
    }

    private async Task<FijiTaxCalculation> CorporateAsync(
        FijiTaxFiling filing, decimal rate, CancellationToken cancellationToken)
    {
        var entries = await db.PostedJournalLines.AsNoTracking()
            .Where(x => x.PostedJournal.OrganisationId == filing.OrganisationId &&
                        x.PostedJournal.EntryDate >= filing.PeriodStart &&
                        x.PostedJournal.EntryDate <= filing.PeriodEnd &&
                        (x.LedgerAccount.Type == AccountType.Revenue ||
                         x.LedgerAccount.Type == AccountType.Expense))
            .Select(x => new { x.LedgerAccountId, x.LedgerAccount.Code, x.LedgerAccount.Name,
                x.LedgerAccount.Type, x.Debit, x.Credit })
            .ToListAsync(cancellationToken);
        foreach (var account in entries.GroupBy(x => new { x.LedgerAccountId, x.Code, x.Name, x.Type }))
        {
            var amount = account.Key.Type == AccountType.Revenue
                ? account.Sum(x => x.Credit - x.Debit)
                : account.Sum(x => x.Debit - x.Credit);
            filing.ScheduleLines.Add(new FijiTaxScheduleLine
            {
                Kind = FijiTaxScheduleLineKind.LedgerAccount,
                TransactionDate = filing.PeriodEnd,
                Description = $"{account.Key.Code} · {account.Key.Name}",
                GrossAmount = Round(amount),
                TaxableAmount = account.Key.Type == AccountType.Revenue ? Round(amount) : Round(-amount),
                IsManual = false,
                SourceType = nameof(LedgerAccount),
                SourceId = account.Key.LedgerAccountId.ToString()
            });
        }
        var profit = filing.ScheduleLines.Where(x => x.Kind == FijiTaxScheduleLineKind.LedgerAccount)
            .Sum(x => x.TaxableAmount);
        var adjustments = filing.ScheduleLines.Where(x => x.IsManual && x.Kind == FijiTaxScheduleLineKind.TaxAdjustment)
            .Sum(x => x.TaxableAmount == 0m ? x.GrossAmount : x.TaxableAmount);
        var credits = filing.ScheduleLines.Where(x => x.IsManual && x.Kind == FijiTaxScheduleLineKind.TaxAdjustment)
            .Sum(x => x.TaxAmount);
        return FijiTaxCalculations.CorporateIncomeTax(profit, adjustments, credits, rate);
    }

    private static FijiTaxCalculation Fbt(FijiTaxFiling filing, decimal rate)
    {
        var value = filing.ScheduleLines.Where(x => x.IsManual && !x.IsExempt && x.Kind == FijiTaxScheduleLineKind.FringeBenefit)
            .Sum(x => x.GrossAmount);
        var result = FijiTaxCalculations.FringeBenefitsTax(value, rate);
        foreach (var line in filing.ScheduleLines.Where(x => x.IsManual && x.Kind == FijiTaxScheduleLineKind.FringeBenefit))
        {
            line.Rate = rate;
            line.TaxableAmount = line.IsExempt ? 0m : Round(line.GrossAmount / (1m - rate));
            line.TaxAmount = line.IsExempt ? 0m : Round(line.TaxableAmount * rate);
        }
        return result;
    }

    private static FijiTaxCalculation Flat(FijiTaxFiling filing, decimal rate)
    {
        var taxable = filing.ScheduleLines.Where(x => x.IsManual && !x.IsExempt)
            .Sum(x => x.TaxableAmount == 0m ? x.GrossAmount : x.TaxableAmount);
        foreach (var line in filing.ScheduleLines.Where(x => x.IsManual))
        {
            line.Rate = rate;
            line.TaxableAmount = line.IsExempt ? 0m : line.TaxableAmount == 0m ? line.GrossAmount : line.TaxableAmount;
            line.TaxAmount = line.IsExempt ? 0m : Round(line.TaxableAmount * rate);
        }
        return FijiTaxCalculations.WithholdingTax(taxable, rate);
    }

    private async Task<FijiTaxCalculation> TourismServiceTaxAsync(
        FijiTaxFiling filing,
        decimal rate,
        CancellationToken cancellationToken)
    {
        var allocations = await db.CustomerReceiptAllocations.AsNoTracking()
            .Where(x =>
                x.CustomerReceipt.OrganisationId == filing.OrganisationId &&
                x.CustomerReceipt.ReceiptDate >= filing.PeriodStart &&
                x.CustomerReceipt.ReceiptDate <= filing.PeriodEnd &&
                x.SalesInvoice.TransactionTourismServiceTaxTotal > 0m &&
                x.SalesInvoice.TransactionTotal > 0m &&
                !db.CustomerReceiptReversals.Any(r =>
                    r.CustomerReceiptId == x.CustomerReceiptId))
            .Select(x => new
            {
                x.Id,
                x.CustomerReceipt.ReceiptDate,
                x.CustomerReceipt.Reference,
                x.TransactionAmount,
                x.SalesInvoice.InvoiceNumber,
                x.SalesInvoice.TransactionTourismServiceTaxTotal,
                x.SalesInvoice.TransactionTotal
            })
            .ToListAsync(cancellationToken);

        foreach (var allocation in allocations)
        {
            var taxCollected = Round(
                allocation.TransactionAmount *
                allocation.TransactionTourismServiceTaxTotal /
                allocation.TransactionTotal);
            var qualifyingChargeCollected = rate == 0m ? 0m : Round(taxCollected / rate);
            filing.ScheduleLines.Add(new FijiTaxScheduleLine
            {
                Kind = FijiTaxScheduleLineKind.TourismServiceTaxCollected,
                TransactionDate = allocation.ReceiptDate,
                Reference = allocation.Reference,
                Description = $"TST collected — {allocation.InvoiceNumber}",
                GrossAmount = Round(allocation.TransactionAmount),
                TaxableAmount = qualifyingChargeCollected,
                Rate = rate,
                TaxAmount = taxCollected,
                IsManual = false,
                SourceType = nameof(CustomerReceiptAllocation),
                SourceId = allocation.Id.ToString(),
                MetadataJson = JsonSerializer.Serialize(new
                {
                    allocation.InvoiceNumber,
                    Basis = "Proportional TST component of receipt allocation"
                })
            });
        }

        return new FijiTaxCalculation(
            Round(allocations.Sum(x => x.TransactionAmount)),
            Round(filing.ScheduleLines
                .Where(x => x.Kind == FijiTaxScheduleLineKind.TourismServiceTaxCollected)
                .Sum(x => x.TaxableAmount)),
            Round(filing.ScheduleLines
                .Where(x => x.Kind == FijiTaxScheduleLineKind.TourismServiceTaxCollected)
                .Sum(x => x.TaxAmount)));
    }

    private static FijiTaxCalculation VariableRate(FijiTaxFiling filing)
    {
        decimal gross = 0m, taxable = 0m, tax = 0m;
        foreach (var line in filing.ScheduleLines.Where(x => x.IsManual))
        {
            if (!line.IsExempt && line.Rate <= 0m)
            {
                throw new InvalidOperationException("Enter the practitioner-confirmed rate for every applicable withholding or levy line.");
            }
            line.TaxableAmount = line.IsExempt ? 0m : line.TaxableAmount == 0m ? line.GrossAmount : line.TaxableAmount;
            line.TaxAmount = line.IsExempt ? 0m : Round(line.TaxableAmount * line.Rate);
            gross += line.GrossAmount;
            taxable += line.TaxableAmount;
            tax += line.TaxAmount;
        }
        return new FijiTaxCalculation(Round(gross), Round(taxable), Round(tax));
    }

    private static FijiTaxCalculation Cgt(FijiTaxFiling filing, decimal rate)
    {
        decimal gross = 0m, taxable = 0m, tax = 0m;
        foreach (var line in filing.ScheduleLines.Where(x => x.IsManual && x.Kind == FijiTaxScheduleLineKind.CapitalDisposal))
        {
            using var metadata = JsonDocument.Parse(line.MetadataJson);
            var cost = metadata.RootElement.GetProperty("CostBase").GetDecimal();
            var disposalCosts = metadata.RootElement.GetProperty("DisposalCosts").GetDecimal();
            var result = FijiTaxCalculations.CapitalGainsTax(line.GrossAmount, cost, disposalCosts, line.IsExempt, rate);
            line.Rate = rate;
            line.TaxableAmount = result.TaxableAmount;
            line.TaxAmount = result.TaxAmount;
            gross += result.GrossAmount;
            taxable += result.TaxableAmount;
            tax += result.TaxAmount;
        }
        return new FijiTaxCalculation(Round(gross), Round(taxable), Round(tax));
    }

    private async Task<FijiTaxCalculation> VatForm5Async(FijiTaxFiling filing, CancellationToken cancellationToken)
    {
        var bills = await db.SupplierBills.AsNoTracking().Include(x => x.Supplier).Include(x => x.Lines)
            .Where(x => x.OrganisationId == filing.OrganisationId &&
                        x.BillDate >= filing.PeriodStart && x.BillDate <= filing.PeriodEnd &&
                        x.Status != BillStatus.Voided)
            .ToListAsync(cancellationToken);
        foreach (var bill in bills)
        {
            var lines = bill.Lines.Where(x => x.VatTreatment == VatTreatment.Standard).ToList();
            if (lines.Count == 0) continue;
            filing.ScheduleLines.Add(new FijiTaxScheduleLine
            {
                Kind = FijiTaxScheduleLineKind.VatInputInvoice,
                TransactionDate = bill.BillDate,
                CounterpartyName = bill.Supplier.Name,
                CounterpartyTin = bill.Supplier.Tin,
                Reference = bill.SupplierReference,
                Description = $"Form 5 input · {bill.BillNumber}",
                GrossAmount = Round(lines.Sum(x => x.GrossAmount)),
                TaxableAmount = Round(lines.Sum(x => x.NetAmount)),
                TaxAmount = Round(lines.Sum(x => x.VatAmount)),
                Rate = lines.First().VatRate,
                IsManual = false,
                SourceType = nameof(SupplierBill),
                SourceId = bill.Id.ToString()
            });
        }
        var credits = await db.SupplierCreditNotes.AsNoTracking()
            .Include(x => x.Supplier)
            .Include(x => x.SupplierBill).ThenInclude(x => x!.Supplier)
            .Where(x => x.OrganisationId == filing.OrganisationId &&
                        x.CreditDate >= filing.PeriodStart && x.CreditDate <= filing.PeriodEnd &&
                        x.VatTotal != 0m)
            .ToListAsync(cancellationToken);
        foreach (var credit in credits)
        {
            var supplier = credit.SupplierBill?.Supplier ?? credit.Supplier;
            var sourceReference = credit.SupplierBill?.BillNumber ?? credit.CreditNoteNumber;
            filing.ScheduleLines.Add(new FijiTaxScheduleLine
            {
                Kind = FijiTaxScheduleLineKind.VatInputCredit,
                TransactionDate = credit.CreditDate,
                CounterpartyName = supplier?.Name,
                CounterpartyTin = supplier?.Tin,
                Reference = credit.CreditNoteNumber,
                Description = $"Form 5 input credit - {sourceReference}",
                GrossAmount = Round(-credit.Total),
                TaxableAmount = Round(-credit.Subtotal),
                TaxAmount = Round(-credit.VatTotal),
                Rate = credit.Subtotal == 0m ? 0m : credit.VatTotal / credit.Subtotal,
                IsManual = false,
                SourceType = nameof(SupplierCreditNote),
                SourceId = credit.Id.ToString()
            });
        }
        var reversals = await db.SupplierCreditNoteReversals.AsNoTracking()
            .Include(x => x.SupplierCreditNote).ThenInclude(x => x.Supplier)
            .Include(x => x.SupplierCreditNote).ThenInclude(x => x.SupplierBill).ThenInclude(x => x!.Supplier)
            .Where(x => x.OrganisationId == filing.OrganisationId &&
                        x.ReversalDate >= filing.PeriodStart && x.ReversalDate <= filing.PeriodEnd &&
                        x.SupplierCreditNote.VatTotal != 0m)
            .ToListAsync(cancellationToken);
        foreach (var reversal in reversals)
        {
            var credit = reversal.SupplierCreditNote;
            var supplier = credit.SupplierBill?.Supplier ?? credit.Supplier;
            var sourceReference = credit.SupplierBill?.BillNumber ?? credit.CreditNoteNumber;
            filing.ScheduleLines.Add(new FijiTaxScheduleLine
            {
                Kind = FijiTaxScheduleLineKind.VatInputCredit,
                TransactionDate = reversal.ReversalDate,
                CounterpartyName = supplier?.Name,
                CounterpartyTin = supplier?.Tin,
                Reference = credit.CreditNoteNumber,
                Description = $"Reversed Form 5 input credit - {sourceReference}",
                GrossAmount = Round(credit.Total),
                TaxableAmount = Round(credit.Subtotal),
                TaxAmount = Round(credit.VatTotal),
                Rate = credit.Subtotal == 0m ? 0m : credit.VatTotal / credit.Subtotal,
                IsManual = false,
                SourceType = nameof(SupplierCreditNoteReversal),
                SourceId = reversal.Id.ToString()
            });
        }
        var schedule = filing.ScheduleLines.Where(x => x.Kind is FijiTaxScheduleLineKind.VatInputInvoice or FijiTaxScheduleLineKind.VatInputCredit).ToList();
        return new FijiTaxCalculation(Round(schedule.Sum(x => x.GrossAmount)),
            Round(schedule.Sum(x => x.TaxableAmount)), Round(schedule.Sum(x => x.TaxAmount)));
    }

    private async Task<FijiTaxCalculation> PayrollAsync(FijiTaxFiling filing, CancellationToken cancellationToken)
    {
        var imports = await db.PayrollIslandPayRunImports.AsNoTracking()
            .Where(x => x.OrganisationId == filing.OrganisationId &&
                        x.PaymentDate >= filing.PeriodStart && x.PaymentDate <= filing.PeriodEnd &&
                        x.Status == PayrollIslandImportStatus.Posted)
            .ToListAsync(cancellationToken);
        var current = imports.GroupBy(x => x.ExternalPayRunId).Select(x => x.OrderByDescending(y => y.Revision).First()).ToList();
        foreach (var run in current)
        {
            var fnu = Round(run.GrossEarnings * 0.01m);
            var obligations = run.EmployeePaye + run.EmployeeFnpf + run.EmployerFnpf + fnu;
            filing.ScheduleLines.Add(new FijiTaxScheduleLine
            {
                Kind = FijiTaxScheduleLineKind.PayrollPayRun,
                TransactionDate = run.PaymentDate,
                Reference = run.PayRunNumber,
                Description = $"PAYE/FNPF/FNU handover · {run.PayRunNumber}",
                GrossAmount = run.GrossEarnings,
                TaxableAmount = run.GrossEarnings,
                TaxAmount = Round(obligations),
                IsManual = false,
                SourceType = nameof(PayrollIslandPayRunImport),
                SourceId = run.Id.ToString(),
                MetadataJson = JsonSerializer.Serialize(new
                {
                    run.EmployeeCount, run.EmployeePaye, run.EmployeeFnpf,
                    run.EmployerFnpf, FnuLevy = fnu, FnuRate = 0.01m
                })
            });
        }
        var lines = filing.ScheduleLines.Where(x => x.Kind == FijiTaxScheduleLineKind.PayrollPayRun).ToList();
        return new FijiTaxCalculation(Round(lines.Sum(x => x.GrossAmount)),
            Round(lines.Sum(x => x.TaxableAmount)), Round(lines.Sum(x => x.TaxAmount)));
    }

    private async Task<FijiTaxFiling> LoadForChangeAsync(Guid organisationId, Guid filingId, CancellationToken ct) =>
        await db.FijiTaxFilings.Include(x => x.ScheduleLines).SingleOrDefaultAsync(
            x => x.Id == filingId && x.OrganisationId == organisationId, ct)
        ?? throw new InvalidOperationException("Fiji tax filing not found.");

    private async Task EnsureViewAsync(string userId, Guid organisationId)
    {
        if (await access.FindAsync(userId, organisationId) is null)
            throw new UnauthorizedAccessException("You cannot access this organisation's Fiji tax workpapers.");
    }

    private async Task EnsurePrepareAsync(string userId, Guid organisationId, CancellationToken ct)
    {
        await EnsureFijiAsync(organisationId, ct);
        if (!await access.CanPostJournalsAsync(userId, organisationId))
            throw new UnauthorizedAccessException("You cannot prepare Fiji tax workpapers for this organisation.");
    }

    private async Task EnsureFijiAsync(Guid organisationId, CancellationToken ct)
    {
        var country = await db.Organisations.Where(x => x.Id == organisationId)
            .Select(x => x.CountryCode).SingleOrDefaultAsync(ct);
        if (!string.Equals(country, "FJ", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The Fiji tax workflow is available only to Fiji organisations.");
    }

    private async Task EnsurePractitionerAsync(string userId, Guid organisationId, CancellationToken ct)
    {
        var allowed = await db.AccountantEngagements.AnyAsync(e =>
            e.ClientOrganisationId == organisationId && e.RevokedAt == null &&
            (e.Access == EngagementAccess.Accountant || e.Access == EngagementAccess.Full) &&
            db.OrganisationMemberships.Any(m => m.OrganisationId == e.PracticeOrganisationId &&
                m.UserId == userId &&
                (m.Role == OrganisationRole.Owner || m.Role == OrganisationRole.Administrator ||
                 m.Role == OrganisationRole.Accountant ||
                 (m.PermissionProfile != null && m.PermissionProfile.CanPostAccounting))), ct);
        if (!allowed)
            throw new UnauthorizedAccessException("An engaged accounting-practice practitioner must perform this review.");
    }

    private static void EnsureEditable(FijiTaxFiling filing)
    {
        if (filing.Status is not (FijiTaxFilingStatus.Draft or FijiTaxFilingStatus.ChangesRequested))
            throw new InvalidOperationException("Only a draft or returned filing can be edited and prepared.");
    }

    public static IReadOnlyList<FijiTaxScheduleLineKind> AllowedManualKinds(FijiTaxType type) =>
        type switch
        {
            FijiTaxType.CorporateIncomeTax => [FijiTaxScheduleLineKind.TaxAdjustment],
            FijiTaxType.FringeBenefitsTax => [FijiTaxScheduleLineKind.FringeBenefit],
            FijiTaxType.ProvisionalTax => [FijiTaxScheduleLineKind.ContractServicePayment],
            FijiTaxType.VatForm5InputSchedule => [],
            FijiTaxType.PayeFnpfFnuHandover => [],
            FijiTaxType.WithholdingTax => [FijiTaxScheduleLineKind.WithholdingPayment],
            FijiTaxType.ResidentInterestWithholdingTax => [FijiTaxScheduleLineKind.InterestPayment],
            FijiTaxType.CapitalGainsTax => [FijiTaxScheduleLineKind.CapitalDisposal],
            FijiTaxType.ConditionalLevy => [FijiTaxScheduleLineKind.ConditionalLevyBase],
            FijiTaxType.TourismServiceTax => [],
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };

    private static DateOnly DefaultDueDate(FijiTaxType type, DateOnly periodEnd)
    {
        if (type == FijiTaxType.CapitalGainsTax) return periodEnd.AddMonths(1);
        var nextMonth = new DateOnly(periodEnd.Year, periodEnd.Month, 1).AddMonths(2).AddDays(-1);
        if (type == FijiTaxType.CorporateIncomeTax)
            return new DateOnly(periodEnd.Year, periodEnd.Month, 1).AddMonths(4).AddDays(-1);
        return nextMonth;
    }

    private static string Hash(FijiTaxFiling filing)
    {
        var canonical = new
        {
            filing.OrganisationId, filing.TaxType, filing.PeriodStart, filing.PeriodEnd,
            Lines = filing.ScheduleLines.OrderBy(x => x.TransactionDate).ThenBy(x => x.Id).Select(x => new
            { x.Kind, x.TransactionDate, x.CounterpartyTin, x.Reference, x.Description,
              x.GrossAmount, x.TaxableAmount, x.Rate, x.TaxAmount, x.IsExempt, x.SourceType, x.SourceId })
        };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(canonical)));
    }

    private void AddAudit(Guid organisationId, string userId, string type, Guid entityId, object data) =>
        db.AuditEvents.Add(new AuditEvent
        {
            OrganisationId = organisationId, UserId = userId, EventType = type,
            EntityType = nameof(FijiTaxFiling), EntityId = entityId.ToString(),
            JsonData = JsonSerializer.Serialize(data)
        });

    private static decimal Round(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);
    private static string Required(string? value, int max, string label)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed)) throw new InvalidOperationException($"Enter the {label}.");
        if (trimmed.Length > max) throw new InvalidOperationException($"The {label} cannot exceed {max} characters.");
        return trimmed;
    }
    private static string? Trim(string? value, int max)
    {
        var trimmed = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        if (trimmed?.Length > max) throw new InvalidOperationException($"The value cannot exceed {max} characters.");
        return trimmed;
    }
}
