# Fiji tax workflow operations

The Tax Centre at `/o/{organisationId}/tax` prepares controlled workpapers for Fiji organisations. It does not submit returns, payroll obligations, or payments to FRCS, FNPF, FNU, or a bank.

## Access and approval boundary

- Organisation owners and accounting users with posting permission can create drafts, maintain manual evidence, prepare workpapers, mark approved workpapers ready, and record references for actions completed externally.
- Rule packs and prepared filings can be approved only by a user in an engaged accounting practice with `Accountant` or `Full` client access and an eligible practice role or permission profile.
- Rule-pack approval and filing approval are separate controls. A rule approval records its version, effective dates, parameters, sources, practitioner, timestamp, and reference.
- Every transition and manual evidence change writes an organisation audit event. Prepared workpapers store a SHA-256 source snapshot.

## Operator workflow

1. Confirm the organisation country is Fiji and its ledger, VAT, supplier, and posted Payroll Island data are current.
2. An engaged practitioner reviews the effective-dated rule sources and records a rule-pack approval for the required workpaper type.
3. Create a draft for the filing period. Add only the manual evidence offered for that workpaper.
4. Select **Prepare and send for review**. The service rebuilds derived lines, calculates totals, fixes the rule version and source hash, and locks editing.
5. The engaged practitioner either approves the prepared snapshot with a review reference or requests changes with notes.
6. After approval, mark the workpaper ready for external handover. A person must file and pay through the applicable external authority channel.
7. Only after those external actions occur, record their references in Account Island. These actions store evidence; they do not transmit anything.

## Workpaper sources

| Workpaper | Source or evidence |
|---|---|
| Corporate income tax (CIT) | Posted revenue and expense ledger balances, plus manual tax adjustments and credits |
| Fringe benefits tax (FBT) | Manual benefit evidence; quarters must be complete calendar quarters |
| Provisional tax | Manual VAT-exclusive contract-service payments |
| VAT Form 5 input schedule | Supplier bills, supplier credits, and credit reversals in the period |
| PAYE / FNPF / FNU handover | Latest revisions of posted Payroll Island pay-run imports; no employee-level payroll calculation occurs here |
| Withholding tax | Manual payment evidence and practitioner-confirmed line rates |
| Resident interest withholding tax (RIWT) | Manual resident-interest payment evidence |
| Capital gains tax (CGT) | Manual disposal proceeds, cost base, disposal costs, and exemption review |
| Conditional levies | Manual applicable levy bases and practitioner-confirmed line rates |

## Deployment and support

Apply the `AddFijiTaxWorkflow` EF Core migration through the normal deployment process. Do not run ad-hoc changes against production data. If a workpaper is wrong after preparation, the practitioner must request changes; edit the returned draft and prepare a new immutable snapshot. Tax rules are effective-dated software controls, not legal advice, and must be re-reviewed when legislation or authority guidance changes.

## Provider-native seven-year retention

The compatibility database store remains the development default. Production must use the `azure-blob` provider with a storage account/container that has **immutable storage with versioning enabled**. Supply the connection string through the deployment secret `DocumentStorage__Azure__ConnectionString`, set `DocumentStorage__Provider=azure-blob`, keep `DocumentStorage__RequireNativeRetentionLock=true`, and leave `DocumentStorage__RequiredRetentionYears=7`. The retention page will only show **Production ready** after it can reach the container and verify the native capability. No connection string or access key is stored in the application database.
