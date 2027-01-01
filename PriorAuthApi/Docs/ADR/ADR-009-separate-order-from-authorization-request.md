# ADR-009: Separate the Order from the Authorization Request — Adopt a PAS-Shaped Claim at the Boundary

**Status:** Deferred — ADR-001 still applies  
**Date:** 2026-12 (deferred 2027-01)

---

## Why this is deferred

This document describes the target model for a real payer integration. It is kept as a reference and is not planned work.

ADR-001 chose the simpler model on purpose and acknowledged that `Claim` is the correct resource for a full PAS implementation. That choice still fits a demo whose focus is the rules engine, the dynamic form and asynchronous evaluation. Splitting the order from the request would touch the schema, the API and the portal without changing how a determination is made.

Comparing the model with PAS did show costs that ADR-001 had not spelled out. The main one is that a request cannot be corrected and resubmitted.

**Revisit this if:**
- the portal needs to exchange requests with a real EHR or payer
- prescribers need to correct and resubmit a request
- a patient can have more than one plan

The rest of this document is the original proposal, with corrections where it described unmerged work as finished.

---

## Context

ADR-001 made `ServiceRequest` the prior authorization envelope, with an optional child `MedicationRequest` for drug PAs, and rejected `Claim` / `ClaimResponse` as too much overhead. That was the right call for getting to the parts that drive a determination: the rules engine, the dynamic form, and asynchronous evaluation. Those now exist. The envelope decision would stand in the way of features such as resubmission and plan-aware requests, and it simplifies the domain in ways that show up in the code.

### What the current model conflates

In FHIR and in Da Vinci PAS, two different things exist:

| | The order | The authorization request |
|---|---|---|
| FHIR resource | `ServiceRequest` / `MedicationRequest` | `Claim` with `use = preauthorization` |
| Nature | Clinical | Administrative / financial |
| Owner | Provider (lives in the EHR) | Addressed to one payer under one Coverage |
| Lifecycle | Exists whether or not PA is needed | Submitted, pended, decided, resubmitted |
| Response | None | `ClaimResponse` with a decision and an authorization number |

PAS does not replace the order with the Claim; it **wraps** it. Each `Claim.item` points at the order through the PAS `requestedService` extension. `PriorAuthRequest` today is both things at once: it holds the clinical service code *and* the authorization status, determination date and reviewer notes.

### Concrete costs observed

1. **No resubmission.** A request that is denied or missing information cannot be amended, because the order and the authorization attempt are one row. There is nowhere to hang "second attempt for the same order."
2. **The parent/child relationship is not FHIR.** `MedicationRequest` hangs off a `ServiceRequest`-shaped row. In FHIR these are peer resources; a drug order does not need a `ServiceRequest` at all. ADR-001 already acknowledges this.
3. **No Coverage.** The insurer is implied by the payer organization. The system cannot say which plan a request is against, carry a member ID, or handle a patient with two plans.
4. **Diagnosis lives on the rule, not the request.** The ICD-10 indication is reachable only through `AuthRule.IndicationCode`. `Claim.diagnosis` expects it on the request itself, where it is a fact about this patient, not about the policy.
5. **The response is not an object.** The decision is a `Status` value plus a free-form `EvaluationReason` JSON string. There is no authorization number to quote back to the payer and no response resource to return to an external caller.

---

## Decision

**Model the order and the authorization request as separate entities, add Coverage, and expose a PAS-shaped `Claim/$submit` → `ClaimResponse` boundary.** Storage stays relational (ADR-002 still holds); the FHIR shape is produced at the edge.

### 1. Relational model changes

| Change | Detail |
|---|---|
| **New `Coverage`** | `PatientId`, `PayerOrganizationId`, `MemberId`, `PlanName`, `Status`, `PeriodStart`, `PeriodEnd`. One seeded coverage per demo patient. |
| **`Organization.Type`** | New enum `Provider` / `Payer`. Existing rows are providers; seed at least one payer. Avoids a parallel `Payer` table for what FHIR models as one resource. |
| **New `ServiceRequest`** | The procedure order: `PatientId`, `PractitionerId`, `Code`, `CodeSystem`, `CodeDisplay`, `Priority`, `AuthoredOn`. `ServiceCode*` and `Priority` move here from `PriorAuthRequest`. |
| **`MedicationRequest` becomes a peer** | Gains `PatientId`, `PractitionerId`, `AuthoredOn`. Drops its FK to `PriorAuthRequest`. |
| **`PriorAuthRequest` becomes the Claim** | Keeps its table name to limit churn. Adds `CoverageId`, `DiagnosisCode` (copied from the rule's `IndicationCode` at submission), nullable `ServiceRequestId` and `MedicationRequestId` with a check constraint that **exactly one** is set, `PreAuthRef` (issued on approval), and `RelatedRequestId` (the attempt this one resubmits). |

`PriorAuthRequest.AuthRuleId`, `ClinicalData`, `Status`, `ReviewerNotes`, `EvaluationReason` and the timestamps are unchanged, so the Function and `AuthEvaluationEngine` need no logic changes.

One request carries one item. Multi-line claims are out of scope; the single item is produced at the boundary rather than modeled as a `ClaimItem` table.

### 2. Boundary

- **Keep `POST /priorauth`** for the React portal, which does not speak FHIR. Add **`POST /Claim/$submit`** as a second front door for EHR-style clients. Both map into one application-level submit command, so validation stays in one place, along with the specialty check and the transactional outbox (deferred in ADR-008) if those are merged.
- **`$submit` responds synchronously with a pended `ClaimResponse` (A4).** Evaluation is already asynchronous. PAS explicitly supports a pended response followed by a final one, so the existing Service Bus → Function pipeline maps onto PAS without redesign.
- **Final status** is retrievable through `GET /ClaimResponse?request={id}` initially. `Claim/$inquire` and Subscription notifications are later work.
- **Use the Firely SDK (`Hl7.Fhir.R4`) at this boundary only**, for the Bundle model, serialization and reference resolution. This **amends ADR-002**, which rejected the SDK. That rejection still holds for persistence and internal DTOs. The rationale changes at `$submit` because building a Bundle with `fullUrl` cross-references by hand is error-prone, and parsing an inbound Bundle without a model means rewriting the SDK badly.

### 3. Mapping

**Claim (inbound or outbound)**

| PAS element | Source |
|---|---|
| `Claim.status` | `active` |
| `Claim.use` | `preauthorization` |
| `Claim.type` | `professional` for procedures; see "Pharmacy benefit" below for drugs |
| `Claim.patient` | `Patient` |
| `Claim.provider` | Requesting `Practitioner` and their `Organization` |
| `Claim.insurer` | `Coverage.PayerOrganization` |
| `Claim.insurance[0].coverage` | `Coverage` |
| `Claim.priority` | `ServiceRequest.Priority` (`routine` by default) |
| `Claim.diagnosis[0]` | `PriorAuthRequest.DiagnosisCode` (ICD-10-CM) |
| `Claim.item[0].productOrService` | Billing code: CPT / HCPCS from the order |
| `Claim.item[0]` `requestedService` extension | Reference to the `ServiceRequest` or `MedicationRequest` |
| `Claim.supportingInfo` | `ClinicalData`; ideally a `QuestionnaireResponse` (see "Out of scope") |
| `Claim.related` | `RelatedRequestId`, relationship `prior` |

**ClaimResponse (outbound)**

| Portal `Status` | `reviewAction` (X12 306) | Notes |
|---|---|---|
| `Submitted` | A4 Pended | Evaluation in progress |
| `UnderReview` | A4 Pended | With a clinical reviewer |
| `NeedsMoreInfo` | A4 Pended | Missing fields listed in the response; resubmission links through `Claim.related` |
| `Approved` | A1 Certified in total | `preAuthRef` = `PriorAuthRequest.PreAuthRef` |
| `Denied` | A3 Not certified | Reasons from `EvaluationReason` |
| `Cancelled` | C Cancelled | |
| `Draft` | — | No ClaimResponse is produced |

Confirm these codes against the PAS reviewAction ValueSet before implementing; the IG version pinned at that time is authoritative.

### 4. Pharmacy benefit

In practice, prior authorizations for drugs dispensed under the **pharmacy benefit** (likely Wegovy and Xarelto here) go through **NCPDP SCRIPT ePA**, not PAS. CMS-0057-F's prior authorization API requirements also exclude drugs. Drugs billed under the **medical benefit** (HCPCS J-codes for provider-administered drugs) are in PAS scope.

For this project, `$submit` accepts all seeded scenarios for learning purposes, but documentation must not claim the drug flows reflect industry practice. Procedure scenarios (MRI knee, BRCA testing) are the reference PAS examples.

---

## Migration plan

Each phase ships on its own and keeps the app working. `DemoResetFunction` reseeds daily, so production backfill risk is low. The migrations should still backfill properly, both as practice and so that local databases survive.

1. **Coverage.** Add `Organization.Type`, the `Coverage` table and seeding, and nullable `PriorAuthRequest.CoverageId`. Backfill, then make it required. The portal selects the patient's active coverage automatically.
2. **Split the order.** Create `ServiceRequests` and backfill from `PriorAuthRequest.ServiceCode*`. Add `PatientId`/`PractitionerId` to `MedicationRequest`. Add `ServiceRequestId`/`MedicationRequestId` and the exactly-one check constraint to `PriorAuthRequest`, then drop the old `MedicationRequest` → `PriorAuthRequest` FK and the moved columns. Update `POST /priorauth` to create the order and the request in the same transaction, along with the outbox row if the outbox has been added by then.
3. **Request facts.** Add `DiagnosisCode`, `PreAuthRef` (issued by the Function on approval and by the reviewer decision endpoint) and `RelatedRequestId`. Record missing information as `NeedsMoreInfo` (the Function currently saves it as `Denied`) and add a resubmit endpoint for it.
4. **FHIR boundary.** Add a `ClaimBundleMapper` using Firely, `POST /Claim/$submit` and `GET /ClaimResponse`. Integration tests post a hand-written PAS Bundle for the MRI knee scenario and assert a pended response, then the final A1 once the Function runs. Optional: run the HL7 FHIR Validator against the PAS profiles in CI.

---

## Alternatives considered

- **Keep ADR-001 and document the gaps further.** Originally rejected, because resubmission and coverage were expected to be the next features and both require the split. They are no longer planned, so this is the current approach.
- **Store raw FHIR JSON, or move to a FHIR server (Azure Health Data Services).** Deferred. It would get closer to conformance but discards the relational queries and EF Core work this project demonstrates, and adds running cost. Revisit if CRD/DTR are added, since those depend on a FHIR API over clinical data.
- **Model the full Claim relationally (`ClaimItem`, `ClaimSupportingInfo`, …).** Rejected. Single-item requests cover every seeded scenario, and producing the structure at the boundary follows ADR-002.

---

## Consequences

**Positive**
- The domain model matches the domain: an order can exist without a PA, and one order can have several authorization attempts.
- Unblocks `NeedsMoreInfo` resubmission and plan-aware requests.
- External clients can submit a recognizable PAS Bundle and get a `ClaimResponse` back. The existing async pipeline becomes PAS's pended-then-final flow instead of a custom status poll.
- The project can say "PAS-shaped at the boundary, relational inside" instead of "FHIR-informed," which is a much easier claim to check.

**Negative**
- More tables and joins, and more setup in test fixtures for every request (patient + coverage + order + request).
- A Firely dependency, scoped to one boundary, and a partial revision of ADR-002.
- `SubmitPriorAuthDto` and the React submission flow change: coverage is shown (and later selectable), and the order is created explicitly.
- Still not conformant. No US Core profile validation, no X12 278, no Subscriptions or `$inquire` at first, and no CRD or DTR. This ADR moves the envelope; it does not certify anything.

**Out of scope (future ADRs)**
- Replacing `FormDefinition` / `ClinicalData` with `Questionnaire` / `QuestionnaireResponse` (DTR alignment). This ADR leaves room for it: `Claim.supportingInfo` is where a QuestionnaireResponse would attach.
- A CRD endpoint (CDS Hooks `order-sign`) that returns a coverage card when an `AuthRule` matches.
- Replacing `RuleDefinition` with CQL.
