# ADR-003: AuthRule Schema Design — IndicationCode as Load-Bearing Field, JSON Columns for Rule and Form Definitions

**Status:** Accepted  
**Date:** 2025-04

---

## Context

`AuthRule` is the core configuration entity that drives PA evaluation. It defines, for a given drug or procedure, what clinical criteria must be met for authorization. Several design questions came up during modeling:

1. **How to key an AuthRule?** A drug like Humira (adalimumab) is used for rheumatoid arthritis, plaque psoriasis, Crohn's disease, and more. The PA criteria — required clinical data, step therapy requirements, documentation — are entirely different per indication. A single `Code` (e.g., RxNorm 353484) is not a sufficient key.
2. **How to represent the form structure that drives clinical data collection?** The questions asked during a PA submission vary by drug and indication. Hardcoding columns would make every new scenario a schema migration.
3. **How to represent evaluation rules?** Rules like "patient must have tried and failed methotrexate for at least 3 months" are structured data, not simple booleans.

---

## Decision

**On keying:** `AuthRule` has a unique constraint on `(Code, IndicationCode)`. `IndicationCode` is a load-bearing field, not a label. Procedures use CPT codes and drugs use RxNorm brand-name codes. Two brands of the same molecule have different codes (e.g., Ozempic 1991307 vs. Wegovy 2553502), so each gets a separate `AuthRule` record — same active ingredient, different payer adjudication path.

`Code` and `IndicationCode` are mapped as `nvarchar(50)` rather than the EF Core default of `nvarchar(max)`. This is not just a sizing preference: SQL Server cannot build an index — unique or otherwise — on an `nvarchar(max)` column, since index key columns are capped at 900 bytes and `max` is explicitly unbounded. The constraint could not have been created without first bounding these columns. CPT/RxNorm/ICD-10 codes are short, fixed-format identifiers, so `nvarchar(50)` is a comfortably safe and appropriate ceiling.

`AuthRule` also carries two display-oriented fields that keep the API readable without requiring joins:
- `DisplayName` — the drug or service name (e.g., "Humira (adalimumab)")
- `IndicationDisplayName` — the indication label (e.g., "Rheumatoid Arthritis")

**On form structure:** A `FormDefinition` JSON column stores the field schema that drives clinical data collection on the submission form. It is deserialized to `JsonElement` at the API layer so it returns as a proper JSON object rather than an escaped string. The field names in `FormDefinition` serve as the keys in `ClinicalData` (see ADR-004).

**On evaluation rules:** A `RuleDefinition` JSON column stores the structured criteria used during PA evaluation — step therapy requirements, quantity limits, diagnostic thresholds. Same `JsonElement` deserialization pattern as `FormDefinition`.

---

## Consequences

- Adding a new PA scenario (new drug/indication pair) requires no schema migration — only a new `AuthRule` seed record with a `FormDefinition` and `RuleDefinition` appropriate to that scenario.
- The `(Code, IndicationCode)` unique constraint enforces data integrity at the database level and makes the intent explicit: the combination, not the code alone, identifies a rule.
- **Known gap, since resolved:** an earlier revision of this ADR described the `(Code, IndicationCode)` uniqueness as database-enforced when in fact no such index existed in the migration history — the constraint had only ever been documented, not built. Attempting to add it surfaced a second latent issue: `Code` and `IndicationCode` were mapped as `nvarchar(max)`, which SQL Server cannot index at all. Both issues are now fixed — the columns were narrowed to `nvarchar(50)` and the unique index was added in a follow-up migration — but the sequence is a useful reminder that a documented constraint isn't a real constraint until it's verified against the actual migration output.
- **Corrected drug codes (2027-01-01):** the original seed data mixed HCPCS and RxNorm codes, and several were wrong: Ozempic used J3101 (tenecteplase), Xarelto used RxNorm 1599538 (edoxaban), and Humira used J0135 (replaced by J0139 after 2024). Nothing caught this because the engine treats a code only as a lookup key. All drugs now use RxNorm brand-name codes, checked against the NIH RxNav API. A production system should load codes from a maintained source and validate them rather than hand-enter them.
- `FormDefinition` and `RuleDefinition` as JSON columns sacrifice queryability inside those structures in exchange for flexibility. For the current scope (5 seeded scenarios, no dynamic rule authoring UI), this is the right tradeoff.
- The `JsonElement` deserialization pattern requires care at the EF Core / serialization boundary — `HasColumnType("nvarchar(max)")` with `JsonStringEnumConverter` registered globally handles this cleanly.
- Gold carding is not implemented. It was considered (auto-approval for high-performing prescribers) but scoped out as a future enhancement.