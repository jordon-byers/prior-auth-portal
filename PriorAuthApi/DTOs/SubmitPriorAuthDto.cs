using System.Text.Json;

namespace PriorAuthApi.DTOs
{
    public record SubmitPriorAuthDto(
        string Priority,                              // "routine" | "urgent"
        CodeableConceptDto Code,                      // CPT or RxNorm
        int PatientId,
        IList<string> ReasonCode,         // ICD-10 indication(s)
        Dictionary<string, JsonElement>? ClinicalData, // FormDefinition-keyed responses
        MedicationRequestDto? MedicationRequest       // null for procedure/diagnostic PAs
    );
}