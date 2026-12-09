using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TinkerFlow.API.DTOs;
using TinkerFlow.Domain.Entities;
using TinkerFlow.Domain.Enums;
using TinkerFlow.Infrastructure;

namespace TinkerFlow.API.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class ProjectsController : ControllerBase
{
    private readonly TinkerFlowDbContext _context;

    public ProjectsController(TinkerFlowDbContext context)
    {
        _context = context;
    }

    [HttpGet]
    public async Task<IActionResult> GetProjects([FromQuery] ProjectSoftware? software = null, [FromQuery] bool? isAdvanced = null)
    {
        var query = _context.Projects.AsNoTracking().AsQueryable();

        if (software.HasValue)
        {
            query = query.Where(p => p.Software == software.Value);
        }

        if (isAdvanced.HasValue)
        {
            query = query.Where(p => (p.IsAdvanced || p.Software == ProjectSoftware.SolidWorks) == isAdvanced.Value);
        }

        var projects = await query
            .OrderBy(p => p.IsAdvanced || p.Software == ProjectSoftware.SolidWorks)
            .ThenBy(p => p.SequenceOrder)
            .ThenBy(p => p.Name)
            .ToListAsync();
        return Ok(projects);
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> GetProject(Guid id)
    {
        var project = await _context.Projects.FindAsync(id);
        if (project == null)
        {
            return NotFound(new {message = "Nie znaleziono projektu o podanym ID."});
        }
        
        return Ok(new ProjectResponse(
            project.Id, 
            project.Name, 
            project.Code, 
            project.SequenceOrder, 
            project.IsPractice, 
            project.IsYearBoundary,
            project.Software,
            project.IsAdvanced
        ));
    }
    
    [HttpPost]
    [Authorize(Roles = "Admin,Coordinator")]
    public async Task<IActionResult> AddProject([FromBody] CreateProjectRequest request)
    {
        var trimmedName = request.Name?.Trim() ?? string.Empty;
        var trimmedCode = request.Code?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(trimmedName))
        {
            return BadRequest(new { message = "Nazwa projektu jest wymagana." });
        }

        var effectiveIsAdvanced = request.IsAdvanced || request.Software == ProjectSoftware.SolidWorks;

        var existingProject = await _context.Projects.FirstOrDefaultAsync(p =>
            (!string.IsNullOrEmpty(trimmedCode) && p.Code.ToLower() == trimmedCode.ToLower()) ||
            (p.Name.ToLower() == trimmedName.ToLower() && (p.IsAdvanced || p.Software == ProjectSoftware.SolidWorks) == effectiveIsAdvanced));

        if (existingProject != null)
        {
            string reason = !string.IsNullOrEmpty(trimmedCode) && existingProject.Code.Equals(trimmedCode, StringComparison.OrdinalIgnoreCase)
                ? $"Projekt z kodem '{trimmedCode}' już istnieje ({existingProject.Name})."
                : $"Projekt o nazwie '{trimmedName}' już istnieje na tej liście{(string.IsNullOrEmpty(existingProject.Code) ? "" : $" (kod: {existingProject.Code})")}.";

            return Conflict(new { message = reason });
        }

        int targetSequenceOrder;
        if (request.SequenceOrder.HasValue && request.SequenceOrder.Value > 0)
        {
            targetSequenceOrder = request.SequenceOrder.Value;
        }
        else
        {
            var maxOrder = await _context.Projects
                .Where(p => (p.IsAdvanced || p.Software == ProjectSoftware.SolidWorks) == effectiveIsAdvanced)
                .MaxAsync(p => (int?)p.SequenceOrder) ?? 0;
            targetSequenceOrder = maxOrder + 1;
        }

        var newProject = new Project
        {
            Id = Guid.NewGuid(),
            Name = trimmedName,
            Code = trimmedCode,
            SequenceOrder = targetSequenceOrder,
            IsPractice = request.IsPractice,
            IsYearBoundary = request.IsYearBoundary,
            Software = request.Software,
            IsAdvanced = effectiveIsAdvanced
        };

        _context.Projects.Add(newProject);
        await _context.SaveChangesAsync();

        var response = new ProjectResponse(
            newProject.Id, 
            newProject.Name, 
            newProject.Code, 
            newProject.SequenceOrder, 
            newProject.IsPractice, 
            newProject.IsYearBoundary,
            newProject.Software,
            newProject.IsAdvanced
        );
        
        return CreatedAtAction(nameof(GetProject), new { id = newProject.Id }, response);
    }
    
    [HttpPost("bulk")]
    [Authorize(Roles = "Admin,Coordinator")]
    public async Task<IActionResult> AddProjectsBulk([FromBody] List<CreateProjectRequest> requests)
    {
        if (!requests.Any())
        {
            return BadRequest(new { message = "Lista projektów jest pusta." });
        }

        var newProjects = new List<Project>();
        
        var existingProjects = await _context.Projects
            .Select(p => new { p.Code, p.Name, IsAdv = p.IsAdvanced || p.Software == ProjectSoftware.SolidWorks, p.SequenceOrder })
            .ToListAsync();

        int maxStdOrder = existingProjects.Where(p => !p.IsAdv).Select(p => (int?)p.SequenceOrder).Max() ?? 0;
        int maxAdvOrder = existingProjects.Where(p => p.IsAdv).Select(p => (int?)p.SequenceOrder).Max() ?? 0;

        foreach (var req in requests)
        {
            var codeTrimmed = req.Code?.Trim() ?? string.Empty;
            var nameTrimmed = req.Name?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(nameTrimmed)) continue;

            var effectiveIsAdv = req.IsAdvanced || req.Software == ProjectSoftware.SolidWorks;

            var existsInDb = existingProjects.Any(p => 
                (!string.IsNullOrEmpty(codeTrimmed) && p.Code.Equals(codeTrimmed, StringComparison.OrdinalIgnoreCase)) || 
                (p.Name.Equals(nameTrimmed, StringComparison.OrdinalIgnoreCase) && p.IsAdv == effectiveIsAdv));

            var existsInBatch = newProjects.Any(p =>
                (!string.IsNullOrEmpty(codeTrimmed) && p.Code.Equals(codeTrimmed, StringComparison.OrdinalIgnoreCase)) ||
                (p.Name.Equals(nameTrimmed, StringComparison.OrdinalIgnoreCase) && (p.IsAdvanced || p.Software == ProjectSoftware.SolidWorks) == effectiveIsAdv));

            if (!existsInDb && !existsInBatch)
            {
                int seqOrder;
                if (req.SequenceOrder.HasValue && req.SequenceOrder.Value > 0)
                {
                    seqOrder = req.SequenceOrder.Value;
                    if (effectiveIsAdv) maxAdvOrder = Math.Max(maxAdvOrder, seqOrder);
                    else maxStdOrder = Math.Max(maxStdOrder, seqOrder);
                }
                else
                {
                    seqOrder = effectiveIsAdv ? ++maxAdvOrder : ++maxStdOrder;
                }

                newProjects.Add(new Project
                {
                    Id = Guid.NewGuid(),
                    Name = nameTrimmed,
                    Code = codeTrimmed, 
                    SequenceOrder = seqOrder,
                    IsPractice = req.IsPractice,
                    IsYearBoundary = req.IsYearBoundary,
                    Software = req.Software,
                    IsAdvanced = effectiveIsAdv
                });
            }
        }

        if (newProjects.Any())
        {
            _context.Projects.AddRange(newProjects);
            await _context.SaveChangesAsync();
        }

        return Ok(new { message = $"Pomyślnie dodano {newProjects.Count} nowych projektów. (Pominięto duplikaty)." });
    }

    [HttpPut("{id}")]
    [Authorize(Roles = "Admin,Coordinator")]
    public async Task<IActionResult> UpdateProject(Guid id, [FromBody] UpdateProjectRequest request)
    {
        var existingProject = await _context.Projects.FirstOrDefaultAsync(p => p.Id == id);
        
        if (existingProject == null)
        {
            return NotFound(new { message = "Nie znaleziono projektu o podanym ID." });
        }

        var trimmedName = request.Name?.Trim() ?? string.Empty;
        var trimmedCode = request.Code?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(trimmedName))
        {
            return BadRequest(new { message = "Nazwa projektu jest wymagana." });
        }

        var effectiveIsAdvanced = request.IsAdvanced || request.Software == ProjectSoftware.SolidWorks;

        var conflict = await _context.Projects.FirstOrDefaultAsync(p =>
            p.Id != id && (
                (!string.IsNullOrEmpty(trimmedCode) && p.Code.ToLower() == trimmedCode.ToLower()) ||
                (p.Name.ToLower() == trimmedName.ToLower() && (p.IsAdvanced || p.Software == ProjectSoftware.SolidWorks) == effectiveIsAdvanced)
            ));

        if (conflict != null)
        {
            string reason = !string.IsNullOrEmpty(trimmedCode) && conflict.Code.Equals(trimmedCode, StringComparison.OrdinalIgnoreCase)
                ? $"Projekt z kodem '{trimmedCode}' już istnieje ({conflict.Name})."
                : $"Projekt o nazwie '{trimmedName}' już istnieje na tej liście.";

            return Conflict(new { message = reason });
        }

        existingProject.Name = trimmedName;
        existingProject.Code = trimmedCode;
        existingProject.SequenceOrder = request.SequenceOrder > 0 ? request.SequenceOrder : 1;
        existingProject.IsPractice = request.IsPractice;
        existingProject.IsYearBoundary = request.IsYearBoundary;
        existingProject.Software = request.Software;
        existingProject.IsAdvanced = effectiveIsAdvanced;

        await _context.SaveChangesAsync();

        return NoContent();
    }

    [HttpDelete("{id}")]
    [Authorize(Roles = "Admin,Coordinator")]
    public async Task<IActionResult> DeleteProject([FromRoute] Guid id)
    {
        var project = await _context.Projects.FindAsync(id);

        if (project == null)
        {
            return NotFound(new {message = "Nie znaleziono projektu o podanym ID."});
        }

        var isUsed = await _context.StudentProjects.AnyAsync(sp => sp.ProjectId == id);
        if (isUsed)
        {
            return BadRequest(new {message = "Nie można usunąć projektu, ponieważ jest przypisany do co najmniej jednego ucznia."});
        }
        
        _context.Projects.Remove(project);
        await _context.SaveChangesAsync();
        
        return NoContent();
    }
    
    [HttpGet("{id}/usage")]
    [ProducesResponseType(typeof(ProjectUsageResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetProjectUsage(Guid id)
    {
        // 1. Pobieramy projekt (tymczasowo do anonimowego obiektu, bo to tylko na użytek wewnętrzny metody)
        var project = await _context.Projects
            .Where(p => p.Id == id)
            .Select(p => new {
                p.Id,
                p.Name,
                p.Code
            })
            .FirstOrDefaultAsync();

        if (project == null) return NotFound(new { message = "Projekt nie istnieje." });

        // 2. Pobieramy listę uczniów i od razu mapujemy na mocno typowane DTO
        var students = await _context.StudentProjects
            .Where(sp => sp.ProjectId == id)
            .Select(sp => new ProjectUsageStudentDto(
                sp.StudentId,
                sp.Student.FirstName + " " + sp.Student.LastName,
                sp.Student.Group != null ? sp.Student.Group.Name : "Brak grupy",
                sp.Status
            ))
            .ToListAsync();

        // 3. Zwracamy piękny, udokumentowany obiekt DTO
        var response = new ProjectUsageResponse(
            project.Id,
            project.Name,
            project.Code,
            students
        );

        return Ok(response);
    }
    
    [HttpPost("merge")]
    [Authorize(Roles = "Admin,Coordinator")]
    public async Task<IActionResult> MergeProjects([FromBody] MergeProjectsRequest request)
    {
        // 1. Sprawdź czy projekty istnieją
        var sourceProject = await _context.Projects.FindAsync(request.SourceProjectId);
        var targetProject = await _context.Projects.FindAsync(request.TargetProjectId);

        if (sourceProject == null || targetProject == null)
            return NotFound(new { message = "Jeden z projektów nie istnieje." });

        // 2. Pobierz wszystkie przypisania uczniów z projektu źródłowego
        var sourceAssignments = await _context.StudentProjects
            .Where(sp => sp.ProjectId == request.SourceProjectId)
            .ToListAsync();

        foreach (var assignment in sourceAssignments)
        {
            // Sprawdź czy uczeń nie ma już wpisu w projekcie docelowym
            var existsInTarget = await _context.StudentProjects
                .AnyAsync(sp => sp.StudentId == assignment.StudentId && sp.ProjectId == request.TargetProjectId);

            if (!existsInTarget)
            {
                // Przepisujemy projekt
                assignment.ProjectId = request.TargetProjectId;
                _context.Entry(assignment).State = EntityState.Modified;
            }
            else
            {
                // Jeśli uczeń był w obu, usuwamy ten ze źródłowego (target jest ważniejszy)
                _context.StudentProjects.Remove(assignment);
            }
        }

        await _context.SaveChangesAsync();
    
        // 3. Po migracji usuwamy pusty już projekt źródłowy
        _context.Projects.Remove(sourceProject);
        await _context.SaveChangesAsync();

        return Ok(new { message = $"Pomyślnie przeniesiono uczniów i usunięto projekt {sourceProject.Name}" });
    }

    [HttpPost("reorder")]
    [Authorize(Roles = "Admin,Coordinator")]
    public async Task<IActionResult> ReorderProjects([FromBody] List<ProjectOrderItemDto> items)
    {
        if (items == null || !items.Any())
        {
            return BadRequest(new { message = "Lista zmian kolejności jest pusta." });
        }

        var ids = items.Select(i => i.Id).ToList();
        var projects = await _context.Projects.Where(p => ids.Contains(p.Id)).ToListAsync();

        var itemsDict = items.ToDictionary(i => i.Id, i => i.SequenceOrder);
        foreach (var project in projects)
        {
            if (itemsDict.TryGetValue(project.Id, out var newOrder))
            {
                project.SequenceOrder = newOrder;
            }
        }

        await _context.SaveChangesAsync();
        return Ok(new { message = $"Zaktualizowano kolejność dla {projects.Count} projektów." });
    }
}

