using System.ComponentModel.DataAnnotations;
using TinkerFlow.Domain.Enums;

namespace TinkerFlow.Api.DTOs;

// ==========================================
// 1. KONTRAKTY WEJŚCIOWE (TWORZENIE ZLECENIA)
// ==========================================

public record CreatePrintBatchRequest(
    [Required] Guid GroupId,
    [Required] DateTime LessonDate,
    string? Notes,
    [Required, MinLength(1, ErrorMessage = "Paczka musi zawierać co najmniej jeden wydruk.")] 
    List<PrintJobRequest> ProjectsToPrint,
    bool IsHandledByOffice = false
);

public record PrintJobRequest(
    [Required] Guid StudentId,
    Guid? ProjectId,
    string? CustomName
);

public record ReportNoPrintsRequest(
    [Required] Guid GroupId,
    [Required] DateTime LessonDate,
    string? Reason,
    string? AdditionalNotes
);


// ==========================================
// 2. KONTRAKTY WYJŚCIOWE (WIDOK DLA DRUKARZA)
// ==========================================

// ZAKTUALIZOWANE: Zawiera pełne dane tekstowe grupy i zadań
public record PrintBatchResponse(
    Guid Id,
    Guid GroupId,
    string GroupName,
    Guid BranchId,
    string BranchName,
    DateTime LessonDate,
    DateTime Deadline,
    string? Notes,
    PrintBatchState Status,
    List<PrintJobResponse> PrintJobs,
    DateTime CreatedAt,
    Guid? AssignedPrinterId = null,
    string? AssignedPrinterName = null,
    DayOfWeek? ClassDayOfWeek = null,
    string? PrinterNotes = null,
    string? TinkercadUrl = null,
    bool IsHandledByOffice = false
);

public record TakeoverBatchRequest(
    bool IsHandledByOffice
);

// ZAKTUALIZOWANE: Zawiera imię, nazwisko ucznia oraz czytelną nazwę modelu
public record PrintJobResponse(
    Guid Id,
    Guid StudentId,
    string StudentName,
    Guid? StudentProjectId,
    string ProjectName,
    PrintJobsStates Status
);

public record UpdatePrintBatchRequest(
    [Required] DateTime LessonDate,
    string? Notes,
    [Required, MinLength(1, ErrorMessage = "Paczka po edycji musi zawierać co najmniej jeden wydruk.")] 
    List<PrintJobRequest> ProjectsToPrint
);

// ==========================================
// 3. KONTRAKTY ZMIANY STATUSU (AKCJE DRUKARZA)
// ==========================================

public record UpdatePrintBatchStatusRequest(
    [Required] PrintBatchState Status,
    string? PrinterNotes = null
);

public record UpdatePrinterNotesRequest(
    string? PrinterNotes
);

public record UpdatePrintJobStatusRequest(
    [Required] PrintJobsStates Status
);

public record ConfirmDeliveryRequest(
    [Required] List<Guid> ConfirmedStudentProjectIds
);

// ==========================================
// 4. KONTRAKTY PODSUMOWANIA / ROZLICZENIA
// ==========================================

public record PrinterSummaryResponse(
    int TotalModelsPrinted,
    int TotalModelsFailed,
    int TotalBatchesCompleted,
    int TotalGroups,
    List<PrinterGroupSummaryDto> GroupsSummary,
    BranchPrinterMatrixDto? Matrix = null
);

public record BranchPrinterMatrixDto(
    List<MatrixPrinterColumnDto> Printers,
    List<MatrixBranchRowDto> Branches,
    int GrandTotalPrinted
);

public record MatrixPrinterColumnDto(
    string Key,
    string Name,
    bool IsOffice,
    int TotalPrinted
);

public record MatrixBranchRowDto(
    Guid BranchId,
    string BranchName,
    int TotalPrinted,
    Dictionary<string, int> CountsByPrinter
);

public record PrinterGroupSummaryDto(
    Guid GroupId,
    string GroupName,
    string? BranchName,
    string? AssignedPrinterName,
    int ModelsPrintedCount,
    int ModelsFailedCount,
    int BatchesCount,
    List<PrinterBatchSummaryDto> Batches
);

public record PrinterBatchSummaryDto(
    Guid BatchId,
    DateTime LessonDate,
    DateTime CreatedAt,
    PrintBatchState Status,
    int ModelsPrintedCount,
    int ModelsFailedCount,
    List<PrinterJobSummaryDto> Jobs,
    bool IsHandledByOffice = false
);

public record PrinterJobSummaryDto(
    Guid JobId,
    string StudentName,
    string ProjectName,
    PrintJobsStates Status
);