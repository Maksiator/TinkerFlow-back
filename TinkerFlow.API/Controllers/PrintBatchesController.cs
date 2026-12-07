using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.Security.Claims;
using TinkerFlow.Api.DTOs;
using TinkerFlow.API.Extensions;
using TinkerFlow.Domain.Entities;
using TinkerFlow.Domain.Enums;
using TinkerFlow.Infrastructure; 

namespace TinkerFlow.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class PrintBatchesController : ControllerBase
{
    private readonly TinkerFlowDbContext _context;
    private readonly ILogger<PrintBatchesController> _logger;
    private readonly TinkerFlow.Infrastructure.Services.IAuditLogService _auditLogService;

    public PrintBatchesController(TinkerFlowDbContext context, ILogger<PrintBatchesController> logger, TinkerFlow.Infrastructure.Services.IAuditLogService auditLogService)
    {
        _context = context;
        _logger = logger;
        _auditLogService = auditLogService;
    }

    [HttpPost("send-to-farm")]
    public async Task<IActionResult> SendToFarm([FromBody] CreatePrintBatchRequest request)
    {
        // 1. Walidacja żądania
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        // 2. Pobranie ID trenera
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrEmpty(userIdClaim) || !Guid.TryParse(userIdClaim, out Guid trainerId))
        {
            return Unauthorized(new { message = "Sesja wygasła lub jest nieprawidłowa. Zaloguj się ponownie." });
        }

        using var transaction = await _context.Database.BeginTransactionAsync();

        try
        {
            var group = await _context.Groups.FirstOrDefaultAsync(g => g.Id == request.GroupId);
            if (group == null)
            {
                _logger.LogWarning("Trener {TrainerId} próbował wysłać paczkę dla nieistniejącej grupy {GroupId}.", trainerId, request.GroupId);
                return NotFound(new { message = "Podana grupa nie istnieje w systemie." });
            }

            if (group.Type == GroupType.Standard && request.ProjectsToPrint.Any(p => p.ProjectId.HasValue))
            {
                var projectIds = request.ProjectsToPrint.Where(p => p.ProjectId.HasValue).Select(p => p.ProjectId!.Value).ToList();
                var hasSolidWorks = await _context.Projects.AnyAsync(p => projectIds.Contains(p.Id) && p.Software == ProjectSoftware.SolidWorks);
                if (hasSolidWorks)
                {
                    return BadRequest(new { message = "Projekty SolidWorks mogą być realizowane i drukowane wyłącznie w grupach zaawansowanych." });
                }
            }

            var settings = await _context.SystemSettings.FirstOrDefaultAsync();
            int daysToDeliver = settings?.PrintDeadlineDays ?? 6; 

            var calculatedDeadline = request.LessonDate.Date
                .AddDays(daysToDeliver)
                .AddHours(23)
                .AddMinutes(59)
                .AddSeconds(59);

            // 3. TWORZYMY OBIEKT BATCH (Zanim zaczniemy pętlę!)
            var batch = new PrintBatch
            {
                Id = Guid.NewGuid(),
                GroupId = request.GroupId,
                LessonDate = request.LessonDate.Date,
                Deadline = calculatedDeadline,
                Notes = request.Notes,
                CreatedAt = DateTime.UtcNow,
                CreatedByTrainerId = trainerId,
                Status = PrintBatchState.Pending,
                IsHandledByOffice = request.IsHandledByOffice,
                PrintJobs = new List<PrintJob>()
            };

            var studentProjectIdsToUpdate = new List<Guid>();

            // 4. PRZETWARZAMY JOBY
            foreach (var item in request.ProjectsToPrint)
            {
                Guid? actualStudentProjectId = null;

                if (item.ProjectId.HasValue)
                {
                    // Szukamy rekordu w bazie
                    var sp = await _context.StudentProjects
                        .FirstOrDefaultAsync(x => x.StudentId == item.StudentId && x.ProjectId == item.ProjectId.Value);
                    
                    if (sp != null)
                    {
                        actualStudentProjectId = sp.Id;
                        studentProjectIdsToUpdate.Add(sp.Id);
                    }
                }

                if (actualStudentProjectId == null && string.IsNullOrWhiteSpace(item.CustomName))
                {
                    return BadRequest(new { message = "Projekt niestandardowy musi posiadać zdefiniowaną nazwę." });
                }

                var job = new PrintJob
                {
                    Id = Guid.NewGuid(),
                    PrintBatchId = batch.Id, // Twarde przypisanie relacji!
                    StudentId = item.StudentId,
                    StudentProjectId = actualStudentProjectId,
                    CustomName = item.CustomName ?? (actualStudentProjectId == null ? "Brak nazwy" : null),
                    Status = PrintJobsStates.Pending,
                    CreatedAt = DateTime.UtcNow
                };

                batch.PrintJobs.Add(job);
            }

            // 5. ZAPIS DO BAZY
            _context.PrintBatches.Add(batch);

            // 6. AKTUALIZACJA STATUSÓW DLA TRENERA NA "WYSŁANO DO DRUKU"
            if (studentProjectIdsToUpdate.Any())
            {
                var studentProjects = await _context.StudentProjects
                    .Where(sp => studentProjectIdsToUpdate.Contains(sp.Id))
                    .ToListAsync();

                foreach (var sp in studentProjects)
                {
                    sp.Status = ProjectState.SentToPrint; 
                }
            }

            await _context.SaveChangesAsync();
            await transaction.CommitAsync();

            _logger.LogInformation("Pomyślnie utworzono PrintBatch {BatchId} dla grupy {GroupId}.", batch.Id, request.GroupId);

            var groupName = await _context.Groups.Where(g => g.Id == request.GroupId).Select(g => g.Name).FirstOrDefaultAsync() ?? "Grupa";
            var targetRecipient = request.IsHandledByOffice ? "Biuro (Centrala)" : "Przypisany drukarz";
            await _auditLogService.LogAsync(
                "PrintBatches",
                "SendToFarm",
                $"Trener wysłał paczkę ({batch.PrintJobs.Count} projektów) dla grupy '{groupName}' [Odbiorca: {targetRecipient}]",
                entityId: batch.Id,
                entityName: groupName,
                userId: trainerId,
                ipAddress: HttpContext.GetClientIpAddress());

            return Ok(new { 
                message = request.IsHandledByOffice 
                    ? "Paczka wysłana pomyślnie do realizacji przez Biuro." 
                    : "Paczka wysłana pomyślnie do drukarza.", 
                batchId = batch.Id, 
                deadline = batch.Deadline 
            });
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync();
            _logger.LogError(ex, "Krytyczny błąd podczas tworzenia PrintBatch dla grupy {GroupId}.", request.GroupId);
            return StatusCode(500, new { message = "Wystąpił błąd krytyczny serwera podczas wysyłania do drukarza." });
        }
    }

    [HttpPost("report-no-prints")]
    public async Task<IActionResult> ReportNoPrints([FromBody] ReportNoPrintsRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrEmpty(userIdClaim) || !Guid.TryParse(userIdClaim, out Guid trainerId))
        {
            return Unauthorized(new { message = "Sesja wygasła lub jest nieprawidłowa. Zaloguj się ponownie." });
        }

        var group = await _context.Groups
            .Include(g => g.Branch)
            .FirstOrDefaultAsync(g => g.Id == request.GroupId);

        if (group == null)
        {
            return NotFound(new { message = "Podana grupa nie istnieje w systemie." });
        }

        var lessonDateUtc = DateTime.SpecifyKind(request.LessonDate.Date, DateTimeKind.Utc);

        var reasonText = !string.IsNullOrWhiteSpace(request.Reason) ? request.Reason.Trim() : "Inna technologia (brak wydruków)";
        var noteContent = !string.IsNullOrWhiteSpace(request.AdditionalNotes)
            ? $"{reasonText}: {request.AdditionalNotes.Trim()}"
            : reasonText;

        // Sprawdzamy czy dla tej grupy w tym dniu już nie zgłoszono braku wydruków
        var existingNoPrints = await _context.PrintBatches
            .FirstOrDefaultAsync(b => b.GroupId == request.GroupId && b.LessonDate == lessonDateUtc && b.Status == PrintBatchState.NoPrints);

        if (existingNoPrints != null)
        {
            existingNoPrints.Notes = noteContent;
            existingNoPrints.CreatedAt = DateTime.UtcNow;
            existingNoPrints.CreatedByTrainerId = trainerId;
            await _context.SaveChangesAsync();

            await _auditLogService.LogAsync(
                "PrintBatches",
                "ReportNoPrints",
                $"Trener zaktualizował zgłoszenie braku wydruków dla grupy '{group.Name}' ({noteContent})",
                entityId: existingNoPrints.Id,
                entityName: group.Name,
                userId: trainerId,
                ipAddress: HttpContext.GetClientIpAddress());

            return Ok(new
            {
                message = "Zaktualizowano informację o braku projektów do druku.",
                batchId = existingNoPrints.Id
            });
        }

        var batch = new PrintBatch
        {
            Id = Guid.NewGuid(),
            GroupId = request.GroupId,
            LessonDate = lessonDateUtc,
            Deadline = lessonDateUtc,
            Notes = noteContent,
            CreatedAt = DateTime.UtcNow,
            CreatedByTrainerId = trainerId,
            Status = PrintBatchState.NoPrints,
            PrintJobs = new List<PrintJob>()
        };

        _context.PrintBatches.Add(batch);
        await _context.SaveChangesAsync();

        _logger.LogInformation("Trener {TrainerId} zgłosił brak wydruków dla grupy {GroupId} ({Notes}).", trainerId, request.GroupId, noteContent);

        await _auditLogService.LogAsync(
            "PrintBatches",
            "ReportNoPrints",
            $"Trener zgłosił brak wydruków dla grupy '{group.Name}' ({noteContent})",
            entityId: batch.Id,
            entityName: group.Name,
            userId: trainerId,
            ipAddress: HttpContext.GetClientIpAddress());

        return Ok(new
        {
            message = "Poinformowano drukarza o braku projektów do druku.",
            batchId = batch.Id
        });
    }

    [HttpGet("farm")]
    public async Task<IActionResult> GetBatchesForFarm([FromQuery] PrintBatchState? statusFilter, [FromQuery] bool includeCompleted = false)
    {
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrEmpty(userIdClaim))
            return Unauthorized();

        var userId = Guid.Parse(userIdClaim);
        var user = await _context.Users
            .Include(u => u.UserBranches)
            .FirstOrDefaultAsync(u => u.Id == userId);

        if (user == null)
            return Unauthorized();

        var query = _context.PrintBatches
            .Include(pb => pb.Group)
                .ThenInclude(g => g.Branch)
            .Include(pb => pb.Group)
                .ThenInclude(g => g.AssignedPrinter)
            .Include(pb => pb.PrintJobs)
                .ThenInclude(pj => pj.Student)
            .Include(pb => pb.PrintJobs)
                .ThenInclude(pj => pj.StudentProject)
                    .ThenInclude(sp => sp!.Project) 
            .AsQueryable();

        // Jeśli użytkownik nie jest administratorem, filtrujemy zlecenia
        if (user.Role == UserRole.Printer)
        {
            // Drukarz widzi tylko paczki z grup bezpośrednio do niego przypisanych (z wyłączeniem paczek realizowanych przez Biuro)
            query = query.Where(pb => !pb.IsHandledByOffice && pb.Group != null && pb.Group.AssignedPrinterId == user.Id);
        }
        else if (user.Role == UserRole.Coordinator)
        {
            // Koordynator widzi wszystkie paczki w obrębie swoich oddziałów
            var allowedBranchIds = user.UserBranches.Select(ub => ub.BranchId).ToList();
            query = query.Where(pb => pb.Group != null && allowedBranchIds.Contains(pb.Group.BranchId));
        }
        else if (user.Role == UserRole.Trainer)
        {
            // Trener musi posiadać flagę CanActAsPrinter
            if (!user.CanActAsPrinter)
            {
                return Forbid();
            }
            // Trener widzi wyłącznie paczki ze swoich grup (o ile nie są realizowane przez Biuro)
            query = query.Where(pb => !pb.IsHandledByOffice && pb.Group != null && (pb.Group.AssignedPrinterId == user.Id || pb.Group.PrimaryTrainerId == user.Id));
        }
        else if (user.Role != UserRole.Admin)
        {
            return Forbid();
        }

        // Domyślnie pomijamy zakończone zlecenia, chyba że includeCompleted = true
        if (!includeCompleted)
        {
            query = query.Where(pb => pb.Status != PrintBatchState.Completed);
        }

        // Zgłoszenia "brak wydruków / inna technologia" wygasają automatycznie 7 dni po dacie zajęć (pb.LessonDate)
        var expirationThreshold = DateTime.UtcNow.Date.AddDays(-7);
        query = query.Where(pb => pb.Status != PrintBatchState.NoPrints || pb.LessonDate >= expirationThreshold);

        if (statusFilter.HasValue)
        {
            query = query.Where(pb => pb.Status == statusFilter.Value);
        }

        var batches = await query
            .OrderByDescending(pb => pb.CreatedAt) // Od najnowszych
            .ToListAsync();

        var response = batches.Select(pb => new PrintBatchResponse(
            pb.Id,
            pb.GroupId,
            pb.Group != null ? pb.Group.Name : "Nieznana grupa",
            pb.Group != null ? pb.Group.BranchId : Guid.Empty,
            pb.Group != null && pb.Group.Branch != null ? pb.Group.Branch.Name : "Nieznany oddział",
            pb.LessonDate,
            pb.Deadline,
            pb.Notes,
            pb.Status,
            pb.PrintJobs.Select(pj => new PrintJobResponse(
                pj.Id,
                pj.StudentId,
                pj.Student != null ? $"{pj.Student.FirstName} {pj.Student.LastName}".Trim() : "Nieznany uczeń",
                pj.StudentProjectId,
                pj.StudentProjectId.HasValue && pj.StudentProject?.Project != null 
                    ? pj.StudentProject.Project.Name 
                    : (pj.CustomName ?? "Projekt własny"),
                pj.Status
            )).ToList(),
            pb.CreatedAt,
            pb.IsHandledByOffice ? null : pb.Group?.AssignedPrinterId,
            pb.IsHandledByOffice ? "Biuro" : (pb.Group?.AssignedPrinter != null ? $"{pb.Group.AssignedPrinter.FirstName} {pb.Group.AssignedPrinter.LastName}".Trim() : null),
            pb.Group?.ClassDayOfWeek,
            pb.PrinterNotes,
            pb.Group?.TinkercadUrl,
            pb.IsHandledByOffice
        )).ToList();

        return Ok(response);
    }

    [HttpGet("summary")]
    [Authorize(Roles = "Admin,Printer,Coordinator")]
    public async Task<IActionResult> GetPrinterSummary(
        [FromQuery] DateTime? fromDate,
        [FromQuery] DateTime? toDate,
        [FromQuery] string? printerId,
        [FromQuery] string? dateField = "lessonDate")
    {
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrEmpty(userIdClaim) || !Guid.TryParse(userIdClaim, out var currentUserId))
            return Unauthorized();

        var currentUser = await _context.Users
            .Include(u => u.UserBranches)
            .FirstOrDefaultAsync(u => u.Id == currentUserId);

        if (currentUser == null)
            return Unauthorized();

        var query = _context.PrintBatches
            .Include(pb => pb.Group)
                .ThenInclude(g => g.Branch)
            .Include(pb => pb.Group)
                .ThenInclude(g => g.AssignedPrinter)
            .Include(pb => pb.PrintJobs)
                .ThenInclude(pj => pj.Student)
            .Include(pb => pb.PrintJobs)
                .ThenInclude(pj => pj.StudentProject)
                    .ThenInclude(sp => sp!.Project)
            .Where(pb => pb.Status != PrintBatchState.NoPrints)
            .AsQueryable();

        if (currentUser.Role == UserRole.Printer)
        {
            // Drukarz widzi w swoim rozliczeniu wyłącznie paczki ze swoich grup, które NIE zostały przejęte przez Biuro
            query = query.Where(pb => !pb.IsHandledByOffice && pb.Group != null && pb.Group.AssignedPrinterId == currentUser.Id);
        }
        else if ((currentUser.Role == UserRole.Admin || currentUser.Role == UserRole.Coordinator) && !string.IsNullOrWhiteSpace(printerId))
        {
            if (printerId.Equals("office", StringComparison.OrdinalIgnoreCase))
            {
                query = query.Where(pb => pb.IsHandledByOffice);
            }
            else if (printerId.Equals("unassigned", StringComparison.OrdinalIgnoreCase))
            {
                query = query.Where(pb => !pb.IsHandledByOffice && (pb.Group == null || pb.Group.AssignedPrinterId == null));
            }
            else if (Guid.TryParse(printerId, out var targetPrinterId))
            {
                query = query.Where(pb => !pb.IsHandledByOffice && pb.Group != null && pb.Group.AssignedPrinterId == targetPrinterId);
            }
        }

        if (currentUser.Role == UserRole.Coordinator)
        {
            var allowedBranchIds = currentUser.UserBranches.Select(ub => ub.BranchId).ToList();
            query = query.Where(pb => pb.Group != null && allowedBranchIds.Contains(pb.Group.BranchId));
        }

        if (fromDate.HasValue)
        {
            var fromUtc = DateTime.SpecifyKind(fromDate.Value.Date, DateTimeKind.Utc);
            if (dateField == "createdAt")
                query = query.Where(pb => pb.CreatedAt >= fromUtc);
            else
                query = query.Where(pb => pb.LessonDate >= fromUtc);
        }

        if (toDate.HasValue)
        {
            var toUtc = DateTime.SpecifyKind(toDate.Value.Date.AddDays(1).AddTicks(-1), DateTimeKind.Utc);
            if (dateField == "createdAt")
                query = query.Where(pb => pb.CreatedAt <= toUtc);
            else
                query = query.Where(pb => pb.LessonDate <= toUtc);
        }

        var batches = await query
            .OrderByDescending(pb => pb.LessonDate)
            .ThenByDescending(pb => pb.CreatedAt)
            .ToListAsync();

        var groupsMap = new Dictionary<Guid, (Group Group, List<PrintBatch> Batches)>();

        foreach (var b in batches)
        {
            var gId = b.GroupId;
            if (!groupsMap.TryGetValue(gId, out var tuple))
            {
                tuple = (b.Group, new List<PrintBatch>());
                groupsMap[gId] = tuple;
            }
            tuple.Batches.Add(b);
        }

        int totalModelsPrinted = 0;
        int totalModelsFailed = 0;
        int totalBatchesCompleted = 0;

        var groupsSummary = new List<PrinterGroupSummaryDto>();

        var printerColumnsMap = new Dictionary<string, (string Name, bool IsOffice, int TotalPrinted)>();
        var branchRowsMap = new Dictionary<Guid, (string BranchName, int TotalPrinted, Dictionary<string, int> CountsByPrinter)>();

        foreach (var entry in groupsMap)
        {
            var group = entry.Value.Group;
            var groupBatches = entry.Value.Batches;

            int groupModelsPrinted = 0;
            int groupModelsFailed = 0;
            int groupBatchesCompleted = 0;

            var batchSummaries = new List<PrinterBatchSummaryDto>();

            foreach (var b in groupBatches)
            {
                var isBatchCompleted = b.Status == PrintBatchState.ReadyForCollection || b.Status == PrintBatchState.Completed;
                if (isBatchCompleted)
                {
                    groupBatchesCompleted++;
                }

                int batchPrinted = 0;
                int batchFailed = 0;
                var jobsList = new List<PrinterJobSummaryDto>();

                foreach (var pj in b.PrintJobs)
                {
                    bool isJobPrinted = pj.Status == PrintJobsStates.Printed || (isBatchCompleted && pj.Status != PrintJobsStates.Failed);
                    bool isJobFailed = pj.Status == PrintJobsStates.Failed;

                    if (isJobPrinted) batchPrinted++;
                    if (isJobFailed) batchFailed++;

                    var studentName = pj.Student != null
                        ? $"{pj.Student.FirstName} {pj.Student.LastName}".Trim()
                        : "Nieznany uczeń";

                    var projectName = pj.StudentProjectId.HasValue && pj.StudentProject?.Project != null
                        ? pj.StudentProject.Project.Name
                        : (pj.CustomName ?? "Projekt własny");

                    jobsList.Add(new PrinterJobSummaryDto(
                        pj.Id,
                        studentName,
                        projectName,
                        pj.Status
                    ));
                }

                groupModelsPrinted += batchPrinted;
                groupModelsFailed += batchFailed;

                if (batchPrinted > 0)
                {
                    string effectivePrinterKey;
                    string effectivePrinterName;
                    bool isOfficePrinter = false;

                    if (b.IsHandledByOffice)
                    {
                        effectivePrinterKey = "office";
                        effectivePrinterName = "Biuro";
                        isOfficePrinter = true;
                    }
                    else if (group?.AssignedPrinterId != null && group.AssignedPrinter != null)
                    {
                        effectivePrinterKey = group.AssignedPrinterId.Value.ToString();
                        effectivePrinterName = $"{group.AssignedPrinter.FirstName} {group.AssignedPrinter.LastName}".Trim();
                    }
                    else
                    {
                        effectivePrinterKey = "unassigned";
                        effectivePrinterName = "Brak przypisania";
                    }

                    if (printerColumnsMap.TryGetValue(effectivePrinterKey, out var existingPrinterCol))
                    {
                        printerColumnsMap[effectivePrinterKey] = (existingPrinterCol.Name, existingPrinterCol.IsOffice, existingPrinterCol.TotalPrinted + batchPrinted);
                    }
                    else
                    {
                        printerColumnsMap[effectivePrinterKey] = (effectivePrinterName, isOfficePrinter, batchPrinted);
                    }

                    var branchId = group?.BranchId ?? Guid.Empty;
                    var branchName = group?.Branch?.Name ?? "Nieznany oddział";

                    if (!branchRowsMap.TryGetValue(branchId, out var existingBranchRow))
                    {
                        existingBranchRow = (branchName, 0, new Dictionary<string, int>());
                    }

                    existingBranchRow.CountsByPrinter.TryGetValue(effectivePrinterKey, out var prevCount);
                    existingBranchRow.CountsByPrinter[effectivePrinterKey] = prevCount + batchPrinted;
                    branchRowsMap[branchId] = (existingBranchRow.BranchName, existingBranchRow.TotalPrinted + batchPrinted, existingBranchRow.CountsByPrinter);
                }

                batchSummaries.Add(new PrinterBatchSummaryDto(
                    b.Id,
                    b.LessonDate,
                    b.CreatedAt,
                    b.Status,
                    batchPrinted,
                    batchFailed,
                    jobsList,
                    b.IsHandledByOffice
                ));
            }

            totalModelsPrinted += groupModelsPrinted;
            totalModelsFailed += groupModelsFailed;
            totalBatchesCompleted += groupBatchesCompleted;

            var basePrinterName = group?.AssignedPrinter != null
                ? $"{group.AssignedPrinter.FirstName} {group.AssignedPrinter.LastName}".Trim()
                : null;

            bool allOffice = groupBatches.Count > 0 && groupBatches.All(x => x.IsHandledByOffice);
            bool anyOffice = groupBatches.Any(x => x.IsHandledByOffice);

            string? printerName = allOffice
                ? "Biuro"
                : (anyOffice
                    ? (basePrinterName != null ? $"{basePrinterName} + Biuro" : "Biuro")
                    : basePrinterName);

            groupsSummary.Add(new PrinterGroupSummaryDto(
                group!.Id,
                group.Name,
                group.Branch?.Name,
                printerName,
                groupModelsPrinted,
                groupModelsFailed,
                groupBatches.Count,
                batchSummaries
            ));
        }

        var matrixPrinters = printerColumnsMap
            .Where(kvp => kvp.Value.TotalPrinted > 0)
            .OrderBy(kvp => kvp.Key == "unassigned" ? 2 : (kvp.Value.IsOffice ? 1 : 0))
            .ThenBy(kvp => kvp.Value.Name)
            .Select(kvp => new MatrixPrinterColumnDto(
                kvp.Key,
                kvp.Value.Name,
                kvp.Value.IsOffice,
                kvp.Value.TotalPrinted
            ))
            .ToList();

        var matrixBranches = branchRowsMap
            .Where(kvp => kvp.Value.TotalPrinted > 0)
            .OrderBy(kvp => kvp.Value.BranchName)
            .Select(kvp => new MatrixBranchRowDto(
                kvp.Key,
                kvp.Value.BranchName,
                kvp.Value.TotalPrinted,
                kvp.Value.CountsByPrinter
            ))
            .ToList();

        var matrix = new BranchPrinterMatrixDto(
            matrixPrinters,
            matrixBranches,
            matrixPrinters.Sum(p => p.TotalPrinted)
        );

        var response = new PrinterSummaryResponse(
            totalModelsPrinted,
            totalModelsFailed,
            totalBatchesCompleted,
            groupsSummary.Count,
            groupsSummary.OrderByDescending(g => g.ModelsPrintedCount).ToList(),
            matrix
        );

        return Ok(response);
    }

    [HttpPatch("{batchId:guid}/status")]
    public async Task<IActionResult> UpdateBatchStatus(Guid batchId, [FromBody] UpdatePrintBatchStatusRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        // 1. Zaciągamy paczkę RAZEM z jej wydrukami (Jobami)
        var batch = await _context.PrintBatches
            .Include(pb => pb.PrintJobs)
            .FirstOrDefaultAsync(pb => pb.Id == batchId);
            
        if (batch == null)
            return NotFound(new { message = "Nie znaleziono podanej paczki." });

        // Używamy transakcji, by zaktualizować wszystko naraz
        using var transaction = await _context.Database.BeginTransactionAsync();
        try 
        {
            // Zmiana statusu samej paczki
            batch.Status = request.Status;
            if (request.PrinterNotes != null)
            {
                batch.PrinterNotes = string.IsNullOrWhiteSpace(request.PrinterNotes) ? null : request.PrinterNotes.Trim();
            }

            // 2. KASKADOWA ZMIANA STATUSÓW WYDRUKÓW (BULK UPDATE)
            if (request.Status == PrintBatchState.Printing)
            {
                // Jeśli paczka idzie do druku, wszystkie oczekujące modele też idą do druku
                foreach (var job in batch.PrintJobs.Where(j => j.Status == PrintJobsStates.Pending))
                {
                    job.Status = PrintJobsStates.Printing;
                }
            }
            else if (request.Status == PrintBatchState.ReadyForCollection)
            {
                // Jeśli paczka jest oznaczana jako gotowa do odbioru:
                // Drukujące się i oczekujące modele zmieniamy na Printed, chyba że drukarz oznaczył je jako Failed.
                foreach (var job in batch.PrintJobs.Where(j => j.Status == PrintJobsStates.Printing || j.Status == PrintJobsStates.Pending))
                {
                    job.Status = PrintJobsStates.Printed;
                }
            }
            else if (request.Status == PrintBatchState.Completed)
            {
                // Jeśli paczka jest bezpośrednio zamykana (Completed)
                foreach (var job in batch.PrintJobs.Where(j => j.Status == PrintJobsStates.Printing || j.Status == PrintJobsStates.Pending))
                {
                    job.Status = PrintJobsStates.Failed;
                }

                // Projekty które nie zostały wydrukowane (Failed), cofamy na matrycy z SentToPrint do InProgress
                var failedProjectIds = batch.PrintJobs
                    .Where(j => j.Status == PrintJobsStates.Failed && j.StudentProjectId.HasValue)
                    .Select(j => j.StudentProjectId!.Value)
                    .ToList();

                if (failedProjectIds.Any())
                {
                    var studentProjects = await _context.StudentProjects
                        .Where(sp => failedProjectIds.Contains(sp.Id))
                        .ToListAsync();

                    foreach (var sp in studentProjects)
                    {
                        sp.Status = ProjectState.InProgress;
                    }
                }
            }

            await _context.SaveChangesAsync();
            await transaction.CommitAsync();

            _logger.LogInformation("Zmieniono status paczki {BatchId} na {Status} oraz masowo zaktualizowano jej wydruki.", batchId, request.Status);

            await _auditLogService.LogAsync(
                "PrintBatches",
                "UpdateBatchStatus",
                $"Zmieniono status paczki na: {request.Status}",
                entityId: batch.Id,
                ipAddress: HttpContext.GetClientIpAddress());

            return Ok(new { message = "Status paczki i wydruków zaktualizowany.", newStatus = batch.Status, printerNotes = batch.PrinterNotes });
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync();
            _logger.LogError(ex, "Błąd podczas zmiany statusu paczki {BatchId}", batchId);
            return StatusCode(500, new { message = "Wystąpił błąd podczas masowej aktualizacji." });
        }
    }

    [HttpPatch("{batchId:guid}/printer-notes")]
    [Authorize(Roles = "Admin,Printer,Coordinator,Trainer")]
    public async Task<IActionResult> UpdatePrinterNotes(Guid batchId, [FromBody] UpdatePrinterNotesRequest request)
    {
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrEmpty(userIdClaim) || !Guid.TryParse(userIdClaim, out var userId))
            return Unauthorized();

        var user = await _context.Users
            .Include(u => u.UserBranches)
            .FirstOrDefaultAsync(u => u.Id == userId);
        if (user == null)
            return Unauthorized();

        var batch = await _context.PrintBatches
            .Include(pb => pb.Group)
            .FirstOrDefaultAsync(pb => pb.Id == batchId);
        if (batch == null)
            return NotFound(new { message = "Nie znaleziono podanej paczki." });

        if (user.Role == UserRole.Printer && batch.Group?.AssignedPrinterId != user.Id)
            return Forbid();

        if (user.Role == UserRole.Coordinator)
        {
            var allowedBranchIds = user.UserBranches.Select(ub => ub.BranchId).ToList();
            if (batch.Group != null && !allowedBranchIds.Contains(batch.Group.BranchId))
                return Forbid();
        }

        if (user.Role == UserRole.Trainer)
        {
            if (!user.CanActAsPrinter)
                return Forbid();

            if (batch.Group == null || (batch.Group.AssignedPrinterId != user.Id && batch.Group.PrimaryTrainerId != user.Id))
                return Forbid();
        }

        batch.PrinterNotes = string.IsNullOrWhiteSpace(request.PrinterNotes) ? null : request.PrinterNotes.Trim();
        await _context.SaveChangesAsync();

        await _auditLogService.LogAsync(
            "PrintBatches",
            "UpdatePrinterNotes",
            $"Zaktualizowano notatkę drukarza dla paczki z dnia {batch.LessonDate:yyyy-MM-dd}",
            entityId: batch.Id,
            ipAddress: HttpContext.GetClientIpAddress());

        return Ok(new { message = "Zapisano notatkę dla trenera.", printerNotes = batch.PrinterNotes });
    }

    [HttpPatch("/api/printjobs/{jobId:guid}/status")]
    [HttpPatch("jobs/{jobId:guid}/status")]
    public async Task<IActionResult> UpdateJobStatus(Guid jobId, [FromBody] UpdatePrintJobStatusRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        try
        {
            var job = await _context.PrintJobs
                .Include(pj => pj.PrintBatch)
                    .ThenInclude(pb => pb.PrintJobs)
                .FirstOrDefaultAsync(pj => pj.Id == jobId);

            if (job == null)
                return NotFound(new { message = "Nie znaleziono podanego wydruku." });

            job.Status = request.Status;

            var batch = job.PrintBatch;
            if (batch != null && batch.Status != PrintBatchState.NoPrints)
            {
                var allJobs = batch.PrintJobs?.ToList() ?? new List<PrintJob>();

                // 1. Jeśli wszystkie modele w paczce zostały rozstrzygnięte (Printed lub Failed) -> Do odbioru (nawet jeśli nic nie wydrukowano, by trener otrzymał informację i potwierdził fikcyjny odbiór)
                if (allJobs.Count > 0 && allJobs.All(j => j.Status == PrintJobsStates.Printed || j.Status == PrintJobsStates.Failed))
                {
                    batch.Status = PrintBatchState.ReadyForCollection;
                }
                // 3. Jeśli jakikolwiek model jest w druku lub został wydrukowany (a nie wszystkie są gotowe)
                else if (allJobs.Any(j => j.Status == PrintJobsStates.Printing || j.Status == PrintJobsStates.Printed))
                {
                    batch.Status = PrintBatchState.Printing;
                }
                // 4. Jeśli wszystkie modele są oczekujące (cofnięte)
                else if (allJobs.Count > 0 && allJobs.All(j => j.Status == PrintJobsStates.Pending))
                {
                    batch.Status = PrintBatchState.Pending;
                }
            }

            await _context.SaveChangesAsync();

            _logger.LogInformation("Zmieniono status wydruku {JobId} na {Status}. Status paczki {BatchId}: {BatchStatus}",
                jobId, request.Status, batch?.Id, batch?.Status);

            await _auditLogService.LogAsync(
                "PrintJobs",
                "UpdateJobStatus",
                $"Zmieniono status wydruku na: {request.Status}",
                entityId: job.Id,
                ipAddress: HttpContext.GetClientIpAddress());

            return Ok(new
            {
                message = "Status wydruku zaktualizowany.",
                newStatus = job.Status,
                batchStatus = batch?.Status,
                batchId = batch?.Id
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Błąd podczas zmiany statusu wydruku {JobId}", jobId);
            return StatusCode(500, new { message = "Wystąpił błąd podczas aktualizacji statusu wydruku." });
        }
    }

    [HttpPut("{batchId:guid}")]
    public async Task<IActionResult> UpdateBatch(Guid batchId, [FromBody] UpdatePrintBatchRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrEmpty(userIdClaim) || !Guid.TryParse(userIdClaim, out Guid trainerId))
        {
            return Unauthorized(new { message = "Sesja wygasła lub jest nieprawidłowa. Zaloguj się ponownie." });
        }

        using var transaction = await _context.Database.BeginTransactionAsync();

        try
        {
            var batch = await _context.PrintBatches
                .Include(b => b.PrintJobs)
                .FirstOrDefaultAsync(b => b.Id == batchId);

            if (batch == null)
                return NotFound(new { message = "Podana paczka nie istnieje w systemie." });

            if (batch.Status != PrintBatchState.Pending)
            {
                return BadRequest(new { message = "Nie można edytować paczki, która została już przekazana do druku lub odebrana." });
            }

            var settings = await _context.SystemSettings.FirstOrDefaultAsync();
            int daysToDeliver = settings?.PrintDeadlineDays ?? 6;

            var calculatedDeadline = request.LessonDate.Date
                .AddDays(daysToDeliver)
                .AddHours(23)
                .AddMinutes(59)
                .AddSeconds(59);

            var oldStudentProjectIds = batch.PrintJobs
                .Where(pj => pj.StudentProjectId.HasValue)
                .Select(pj => pj.StudentProjectId!.Value)
                .ToList();

            if (oldStudentProjectIds.Any())
            {
                var oldStudentProjects = await _context.StudentProjects
                    .Where(sp => oldStudentProjectIds.Contains(sp.Id))
                    .ToListAsync();

                foreach (var sp in oldStudentProjects)
                {
                    sp.Status = ProjectState.ReadytoPrint;
                }
            }

            _context.PrintJobs.RemoveRange(batch.PrintJobs);
            batch.PrintJobs.Clear();

            batch.LessonDate = request.LessonDate.Date;
            batch.Deadline = calculatedDeadline;
            batch.Notes = request.Notes;

            var newStudentProjectIdsToUpdate = new List<Guid>();

            foreach (var item in request.ProjectsToPrint)
            {
                if (!item.ProjectId.HasValue && string.IsNullOrWhiteSpace(item.CustomName))
                {
                    return BadRequest(new { message = "Projekt niestandardowy musi posiadać zdefiniowaną nazwę." });
                }

                var job = new PrintJob
                {
                    Id = Guid.NewGuid(),
                    PrintBatchId = batch.Id,
                    StudentId = item.StudentId,
                    StudentProjectId = item.ProjectId,
                    CustomName = item.CustomName,
                    Status = PrintJobsStates.Pending,
                    CreatedAt = DateTime.UtcNow
                };

                batch.PrintJobs.Add(job);

                if (item.ProjectId.HasValue)
                {
                    newStudentProjectIdsToUpdate.Add(item.ProjectId.Value);
                }
            }

            if (newStudentProjectIdsToUpdate.Any())
            {
                var newStudentProjects = await _context.StudentProjects
                    .Where(sp => newStudentProjectIdsToUpdate.Contains(sp.Id))
                    .ToListAsync();

                foreach (var sp in newStudentProjects)
                {
                    sp.Status = ProjectState.SentToPrint;
                }
            }

            await _context.SaveChangesAsync();
            await transaction.CommitAsync();

            _logger.LogInformation("Trener {TrainerId} pomyślnie zaktualizował zawartość paczki {BatchId}.", trainerId, batchId);

            return Ok(new { 
                message = "Paczka została pomyślnie zaktualizowana.", 
                batchId = batch.Id, 
                deadline = batch.Deadline 
            });
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync();
            _logger.LogError(ex, "Krytyczny błąd podczas aktualizacji PrintBatch {BatchId}.", batchId);
            return StatusCode(500, new { message = "Wystąpił błąd krytyczny serwera podczas aktualizacji paczki." });
        }
    }

    [HttpGet("group/{groupId:guid}/ready")]
    public async Task<IActionResult> GetReadyBatchForGroup(Guid groupId)
    {
        var batch = await _context.PrintBatches
            .Include(pb => pb.Group)
                .ThenInclude(g => g.Branch)
            .Include(pb => pb.Group)
                .ThenInclude(g => g.AssignedPrinter)
            .Include(pb => pb.PrintJobs)
                .ThenInclude(pj => pj.Student)
            .Include(pb => pb.PrintJobs)
                .ThenInclude(pj => pj.StudentProject)
                    .ThenInclude(sp => sp!.Project)
            .Where(pb => pb.GroupId == groupId && pb.Status == PrintBatchState.ReadyForCollection)
            .OrderByDescending(pb => pb.CreatedAt)
            .FirstOrDefaultAsync();

        if (batch == null)
            return Ok(null);

        var response = new PrintBatchResponse(
            batch.Id,
            batch.GroupId,
            batch.Group?.Name ?? "Nieznana grupa",
            batch.Group != null ? batch.Group.BranchId : Guid.Empty,
            batch.Group != null && batch.Group.Branch != null ? batch.Group.Branch.Name : "Nieznany oddział",
            batch.LessonDate,
            batch.Deadline,
            batch.Notes,
            batch.Status,
            batch.PrintJobs.Select(pj => new PrintJobResponse(
                pj.Id,
                pj.StudentId,
                pj.Student != null ? $"{pj.Student.FirstName} {pj.Student.LastName}".Trim() : "Nieznany uczeń",
                pj.StudentProjectId,
                pj.StudentProjectId.HasValue && pj.StudentProject?.Project != null 
                    ? pj.StudentProject.Project.Name 
                    : (pj.CustomName ?? "Projekt własny"),
                pj.Status
            )).ToList(),
            batch.CreatedAt,
            batch.IsHandledByOffice ? null : batch.Group?.AssignedPrinterId,
            batch.IsHandledByOffice ? "Biuro" : (batch.Group?.AssignedPrinter != null ? $"{batch.Group.AssignedPrinter.FirstName} {batch.Group.AssignedPrinter.LastName}".Trim() : null),
            batch.Group?.ClassDayOfWeek,
            batch.PrinterNotes,
            batch.Group?.TinkercadUrl,
            batch.IsHandledByOffice
        );

        return Ok(response);
    }

    [HttpPost("{batchId:guid}/delivery-confirm")]
    public async Task<IActionResult> ConfirmDelivery(Guid batchId, [FromBody] ConfirmDeliveryRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        using var transaction = await _context.Database.BeginTransactionAsync();

        try
        {
            var batch = await _context.PrintBatches
                .Include(b => b.PrintJobs)
                .FirstOrDefaultAsync(b => b.Id == batchId);

            if (batch == null)
                return NotFound(new { message = "Podana paczka nie istnieje." });

            if (request.ConfirmedStudentProjectIds.Any())
            {
                var studentProjects = await _context.StudentProjects
                    .Where(sp => request.ConfirmedStudentProjectIds.Contains(sp.Id))
                    .ToListAsync();

                foreach (var sp in studentProjects)
                {
                    sp.Status = ProjectState.Completed; 
                }

                foreach (var job in batch.PrintJobs)
                {
                    if (job.StudentProjectId.HasValue && request.ConfirmedStudentProjectIds.Contains(job.StudentProjectId.Value))
                    {
                        job.Status = PrintJobsStates.Printed;
                    }
                }
            }

            // Projekty z matrycy, które nie zostały wydrukowane (np. Failed / Błąd druku)
            // cofamy ze stanu SentToPrint do InProgress, by trener na matrycy widział, że wymagają dokończenia/poprawy
            var failedOrUnprintedProjectIds = batch.PrintJobs
                .Where(j => j.StudentProjectId.HasValue && !request.ConfirmedStudentProjectIds.Contains(j.StudentProjectId.Value))
                .Select(j => j.StudentProjectId!.Value)
                .ToList();

            if (failedOrUnprintedProjectIds.Any())
            {
                var unprintedStudentProjects = await _context.StudentProjects
                    .Where(sp => failedOrUnprintedProjectIds.Contains(sp.Id))
                    .ToListAsync();

                foreach (var sp in unprintedStudentProjects)
                {
                    sp.Status = ProjectState.InProgress;
                }
            }
        
            batch.Status = PrintBatchState.Completed;
            
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();

            _logger.LogInformation("Trener pomyślnie zweryfikował i odebrał paczkę {BatchId}.", batchId);
            return Ok(new { message = "Odbiór paczki zatwierdzony. Statusy zaktualizowane na Completed." });
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync();
            _logger.LogError(ex, "Błąd podczas zatwierdzania odbioru paczki {BatchId}.", batchId);
            return StatusCode(500, new { message = "Błąd serwera podczas zatwierdzania odbioru." });
        }
    }
    
    [HttpDelete("{batchId:guid}")]
    public async Task<IActionResult> DeleteBatch(Guid batchId)
    {
        using var transaction = await _context.Database.BeginTransactionAsync();
        try
        {
            var batch = await _context.PrintBatches
                .Include(b => b.PrintJobs)
                .FirstOrDefaultAsync(b => b.Id == batchId);

            if (batch == null)
                return NotFound(new { message = "Podana paczka nie istnieje." });

            // 1. Zbieramy ID przypisań projektów, żeby cofnąć im status na matrycy trenera
            var studentProjectIds = batch.PrintJobs
                .Where(pj => pj.StudentProjectId.HasValue)
                .Select(pj => pj.StudentProjectId!.Value)
                .ToList();

            if (studentProjectIds.Any())
            {
                var studentProjects = await _context.StudentProjects
                    .Where(sp => studentProjectIds.Contains(sp.Id))
                    .ToListAsync();

                foreach (var sp in studentProjects)
                {
                    // Wycofujemy z "Wysłano" z powrotem na "Do druku" (żeby trener mógł to znowu wysłać)
                    sp.Status = ProjectState.ReadytoPrint; 
                }
            }

            // 2. Usuwamy powiązane wydruki i paczkę
            _context.PrintJobs.RemoveRange(batch.PrintJobs);
            _context.PrintBatches.Remove(batch);
            
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();

            _logger.LogInformation("Drukarz/Admin usunął paczkę {BatchId}", batchId);

            await _auditLogService.LogAsync(
                "PrintBatches",
                "DeleteBatch",
                $"Usunięto paczkę wydruków ({batch.PrintJobs.Count} modeli)",
                entityId: batch.Id,
                ipAddress: HttpContext.GetClientIpAddress());

            return Ok(new { message = "Paczka została trwale usunięta." });
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync();
            _logger.LogError(ex, "Błąd podczas usuwania paczki {BatchId}", batchId);
            return StatusCode(500, new { message = "Wystąpił błąd krytyczny podczas usuwania paczki." });
        }
    }

    [HttpPatch("{batchId:guid}/takeover")]
    [Authorize(Roles = "Admin,Coordinator")]
    public async Task<IActionResult> TakeoverBatch(Guid batchId, [FromBody] TakeoverBatchRequest request)
    {
        var batch = await _context.PrintBatches
            .Include(pb => pb.Group)
                .ThenInclude(g => g.Branch)
            .Include(pb => pb.Group)
                .ThenInclude(g => g.AssignedPrinter)
            .Include(pb => pb.PrintJobs)
                .ThenInclude(pj => pj.Student)
            .Include(pb => pb.PrintJobs)
                .ThenInclude(pj => pj.StudentProject)
                    .ThenInclude(sp => sp!.Project)
            .FirstOrDefaultAsync(pb => pb.Id == batchId);

        if (batch == null)
            return NotFound(new { message = "Paczka wydruków nie istnieje." });

        batch.IsHandledByOffice = request.IsHandledByOffice;
        await _context.SaveChangesAsync();

        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        Guid.TryParse(userIdClaim, out var currentUserId);

        var actionName = request.IsHandledByOffice ? "TakeoverBatchByOffice" : "ReleaseBatchToPrinter";
        var groupName = batch.Group?.Name ?? "Grupa";
        var details = request.IsHandledByOffice
            ? $"Paczka dla grupy '{groupName}' została przejęta do realizacji przez Biuro."
            : $"Paczka dla grupy '{groupName}' została przekazana/zwrócona do przypisanego drukarza.";

        await _auditLogService.LogAsync(
            "PrintBatches",
            actionName,
            details,
            entityId: batch.Id,
            entityName: groupName,
            userId: currentUserId,
            ipAddress: HttpContext.GetClientIpAddress());

        var response = new PrintBatchResponse(
            batch.Id,
            batch.GroupId,
            batch.Group?.Name ?? "Nieznana grupa",
            batch.Group != null ? batch.Group.BranchId : Guid.Empty,
            batch.Group != null && batch.Group.Branch != null ? batch.Group.Branch.Name : "Nieznany oddział",
            batch.LessonDate,
            batch.Deadline,
            batch.Notes,
            batch.Status,
            batch.PrintJobs.Select(pj => new PrintJobResponse(
                pj.Id,
                pj.StudentId,
                pj.Student != null ? $"{pj.Student.FirstName} {pj.Student.LastName}".Trim() : "Nieznany uczeń",
                pj.StudentProjectId,
                pj.StudentProjectId.HasValue && pj.StudentProject?.Project != null 
                    ? pj.StudentProject.Project.Name 
                    : (pj.CustomName ?? "Projekt własny"),
                pj.Status
            )).ToList(),
            batch.CreatedAt,
            batch.IsHandledByOffice ? null : batch.Group?.AssignedPrinterId,
            batch.IsHandledByOffice ? "Biuro" : (batch.Group?.AssignedPrinter != null ? $"{batch.Group.AssignedPrinter.FirstName} {batch.Group.AssignedPrinter.LastName}".Trim() : null),
            batch.Group?.ClassDayOfWeek,
            batch.PrinterNotes,
            batch.Group?.TinkercadUrl,
            batch.IsHandledByOffice
        );

        return Ok(response);
    }
    [HttpGet("group/{groupId:guid}/history")]
    public async Task<IActionResult> GetGroupBatchesHistory(Guid groupId)
    {
        // Zabezpieczenie - upewniamy się że pytający to zalogowany użytkownik
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrEmpty(userIdClaim))
            return Unauthorized();

        var batches = await _context.PrintBatches
            .Include(pb => pb.Group)
                .ThenInclude(g => g.Branch)
            .Include(pb => pb.Group)
                .ThenInclude(g => g.AssignedPrinter)
            .Include(pb => pb.PrintJobs)
            .ThenInclude(pj => pj.Student)
            .Include(pb => pb.PrintJobs)
            .ThenInclude(pj => pj.StudentProject)
            .ThenInclude(sp => sp!.Project)
            .Where(pb => pb.GroupId == groupId)
            .OrderByDescending(pb => pb.CreatedAt) // Od najnowszych
            .ToListAsync();

        var response = batches.Select(pb => new PrintBatchResponse(
            pb.Id,
            pb.GroupId,
            pb.Group?.Name ?? "Nieznana grupa",
            pb.Group != null ? pb.Group.BranchId : Guid.Empty,
            pb.Group != null && pb.Group.Branch != null ? pb.Group.Branch.Name : "Nieznany oddział",
            pb.LessonDate,
            pb.Deadline,
            pb.Notes,
            pb.Status,
            pb.PrintJobs.Select(pj => new PrintJobResponse(
                pj.Id,
                pj.StudentId,
                pj.Student != null ? $"{pj.Student.FirstName} {pj.Student.LastName}".Trim() : "Nieznany uczeń",
                pj.StudentProjectId,
                pj.StudentProjectId.HasValue && pj.StudentProject?.Project != null 
                    ? pj.StudentProject.Project.Name 
                    : (pj.CustomName ?? "Projekt własny"),
                pj.Status
            )).ToList(),
            pb.CreatedAt,
            pb.IsHandledByOffice ? null : pb.Group?.AssignedPrinterId,
            pb.IsHandledByOffice ? "Biuro" : (pb.Group?.AssignedPrinter != null ? $"{pb.Group.AssignedPrinter.FirstName} {pb.Group.AssignedPrinter.LastName}".Trim() : null),
            pb.Group?.ClassDayOfWeek,
            pb.PrinterNotes,
            pb.Group?.TinkercadUrl,
            pb.IsHandledByOffice
        )).ToList();

        return Ok(response);
    }
}