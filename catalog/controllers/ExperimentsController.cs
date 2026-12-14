using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;

namespace Catalog;

[ApiController]
[Route("api/projects/{projectName}/experiments")]
public class ExperimentsController : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IList<Experiment>>> List(
        [FromServices] IStorageService storageService,
        [FromRoute, Required, ValidName, ValidProjectName] string projectName,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(projectName))
        {
            return BadRequest("a project name is required.");
        }

        var experiments = await storageService.GetExperimentsAsync(projectName, cancellationToken);
        return Ok(experiments);
    }

    [HttpGet("{experimentName}")]
    public async Task<ActionResult<Experiment>> Get(
        [FromServices] IStorageService storageService,
        [FromRoute, Required, ValidName, ValidProjectName] string projectName,
        [FromRoute, Required, ValidName, ValidExperimentName] string experimentName,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(projectName) || string.IsNullOrEmpty(experimentName))
        {
            return BadRequest("a project name and experiment name are required.");
        }

        var experiment = await storageService.GetExperimentAsync(projectName, experimentName, false, cancellationToken);
        return Ok(experiment);
    }

    [HttpGet("{experimentName}/sets")]
    public async Task<ActionResult<IList<string>>> ListSetsForExperiment(
        [FromServices] ExperimentService experimentService,
        [FromRoute, Required, ValidName, ValidProjectName] string projectName,
        [FromRoute, Required, ValidName, ValidExperimentName] string experimentName,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(projectName) || string.IsNullOrEmpty(experimentName))
        {
            return BadRequest("a project name and experiment name are required.");
        }

        var sets = await experimentService.ListSetsForExperimentAsync(projectName, experimentName, cancellationToken);
        return Ok(sets);
    }

    [HttpPut("{experimentName}/sets/{setName}/hidden")]
    public async Task<IActionResult> HideSet(
        [FromServices] IStorageService storageService,
        [FromRoute, Required, ValidName, ValidProjectName] string projectName,
        [FromRoute, Required, ValidName, ValidExperimentName] string experimentName,
        [FromRoute, Required, ValidName] string setName,
        CancellationToken cancellationToken)
    {
        await storageService.HideSetAsync(projectName, experimentName, setName, cancellationToken);
        return Ok();
    }

    [HttpPost]
    public async Task<IActionResult> Add(
        [FromServices] IStorageService storageService,
        [FromRoute, Required, ValidName, ValidProjectName] string projectName,
        [FromBody] Experiment experiment,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(projectName) || experiment is null)
        {
            return BadRequest("a project name and experiment (as body) are required.");
        }

        if (string.IsNullOrEmpty(experiment.Name) || string.IsNullOrEmpty(experiment.Hypothesis))
        {
            return BadRequest("an experiment name and hypothesis are required.");
        }

        if (experiment.Emoji is not null || experiment.Note is not null)
        {
            return BadRequest("experiment display fields must be updated using the display endpoint.");
        }

        await storageService.AddExperimentAsync(projectName, experiment, cancellationToken);
        return Ok();
    }

    [HttpPut("{experimentName}/display")]
    public async Task<ActionResult<Experiment>> UpdateDisplay(
        [FromServices] IStorageService storageService,
        [FromRoute, Required, ValidName, ValidProjectName] string projectName,
        [FromRoute, Required, ValidName, ValidExperimentName] string experimentName,
        [FromBody, Required] CardDisplay display,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(projectName) || string.IsNullOrEmpty(experimentName) || display is null)
        {
            return BadRequest("a project name, experiment name, and display are required.");
        }

        return Ok(await storageService.SetExperimentDisplayAsync(projectName, experimentName, display, cancellationToken));
    }

    [HttpPatch("{experimentName}/baseline")]
    public async Task<IActionResult> SetExperimentAsBaseline(
        [FromServices] IStorageService storageService,
        [FromRoute, Required, ValidName, ValidProjectName] string projectName,
        [FromRoute, Required, ValidName, ValidExperimentName] string experimentName,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(projectName) || string.IsNullOrEmpty(experimentName))
        {
            return BadRequest("a project name and experiment name are required.");
        }

        await storageService.SetExperimentAsBaselineAsync(projectName, experimentName, cancellationToken);
        return Ok();
    }

    [HttpPatch("{experimentName}/sets/{setName}/baseline")]
    public async Task<IActionResult> SetBaselineForExperiment(
        [FromServices] IStorageService storageService,
        [FromRoute, Required, ValidName, ValidProjectName] string projectName,
        [FromRoute, Required, ValidName, ValidExperimentName] string experimentName,
        [FromRoute, Required, ValidName] string setName,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(projectName) || string.IsNullOrEmpty(experimentName) || string.IsNullOrEmpty(setName))
        {
            return BadRequest("a project name, experiment name, and set name are required.");
        }

        await storageService.SetBaselineForExperiment(projectName, experimentName, setName, cancellationToken);
        return Ok();
    }

    /// <summary>
    /// Compares an experiment's sets (permutations) against the baseline using aggregate metrics.
    /// This is the default endpoint for comparing permutations to the baseline.
    /// </summary>
    [HttpGet("{experimentName}/compare")]
    public async Task<ActionResult<Comparison>> Compare(
        [FromServices] ExperimentService experimentService,
        [FromRoute, Required, ValidName, ValidProjectName] string projectName,
        [FromRoute, Required, ValidName, ValidExperimentName] string experimentName,
        CancellationToken cancellationToken,
        [FromQuery(Name = "sets")] string sets = "",
        [FromQuery(Name = "include-tags")] string includeTagsStr = "",
        [FromQuery(Name = "exclude-tags")] string excludeTagsStr = "",
        [FromQuery(Name = "compare-project"), ValidProjectName] string? compareProject = null,
        [FromQuery(Name = "compare-experiment"), ValidExperimentName] string? compareExperiment = null,
        [FromQuery(Name = "compare-set"), ValidName] string? compareSet = null,
        [FromQuery(Name = "ref-set"), ValidName] string? refSet = null,
        [FromQuery(Name = "ref-metric")] string? refMetric = null)
    {
        if (string.IsNullOrEmpty(projectName) || string.IsNullOrEmpty(experimentName))
        {
            return BadRequest("a project name and experiment name are required.");
        }

        if ((compareProject is not null || compareExperiment is not null || compareSet is not null) &&
            (string.IsNullOrWhiteSpace(compareProject) || string.IsNullOrWhiteSpace(compareExperiment) || string.IsNullOrWhiteSpace(compareSet)))
        {
            return BadRequest("compare-project, compare-experiment and compare-set must all be provided.");
        }

        if ((refSet is not null || refMetric is not null) &&
            (string.IsNullOrWhiteSpace(refSet) || string.IsNullOrWhiteSpace(refMetric)))
        {
            return BadRequest("ref-set and ref-metric must both be provided.");
        }

        var target = compareProject is null ? null : new ComparisonTarget(compareProject, compareExperiment!, compareSet!);
        var refFilter = refSet is null ? null : new RefFilter(refSet, refMetric!);
        var comparison = await experimentService.CompareAsync(projectName, experimentName, includeTagsStr, excludeTagsStr, cancellationToken, target, refFilter);
        return Ok(comparison);
    }

    /// <summary>
    /// Breaks down a comparison per ref (ground truth), showing which individual ground truths
    /// improved or regressed. Only use when investigating individual ground truth performance.
    /// For aggregate comparison of a permutation to the baseline, use the Compare endpoint instead.
    /// </summary>
    [HttpGet("{experimentName}/sets/{setName}/compare-by-ref")]
    public async Task<ActionResult<ComparisonByRef>> CompareByRef(
        [FromServices] ExperimentService experimentService,
        [FromRoute, Required, ValidName, ValidProjectName] string projectName,
        [FromRoute, Required, ValidName, ValidExperimentName] string experimentName,
        [FromRoute, Required, ValidName] string setName,
        CancellationToken cancellationToken,
        [FromQuery(Name = "include-tags")] string includeTagsStr = "",
        [FromQuery(Name = "exclude-tags")] string excludeTagsStr = "",
        [FromQuery(Name = "compare-project"), ValidProjectName] string? compareProject = null,
        [FromQuery(Name = "compare-experiment"), ValidExperimentName] string? compareExperiment = null,
        [FromQuery(Name = "compare-set"), ValidName] string? compareSet = null,
        [FromQuery(Name = "ref-set"), ValidName] string? refSet = null,
        [FromQuery(Name = "ref-metric")] string? refMetric = null,
        [FromQuery(Name = "fields")] string? fields = null)
    {
        if (string.IsNullOrEmpty(projectName) || string.IsNullOrEmpty(experimentName) || string.IsNullOrEmpty(setName))
        {
            return BadRequest("a project name, experiment name, and set name are required.");
        }

        if ((compareProject is not null || compareExperiment is not null || compareSet is not null) &&
            (string.IsNullOrWhiteSpace(compareProject) || string.IsNullOrWhiteSpace(compareExperiment) || string.IsNullOrWhiteSpace(compareSet)))
        {
            return BadRequest("compare-project, compare-experiment and compare-set must all be provided.");
        }

        if ((refSet is not null || refMetric is not null) &&
            (string.IsNullOrWhiteSpace(refSet) || string.IsNullOrWhiteSpace(refMetric)))
        {
            return BadRequest("ref-set and ref-metric must both be provided.");
        }

        var target = compareProject is null ? null : new ComparisonTarget(compareProject, compareExperiment!, compareSet!);
        var refFilter = refSet is null ? null : new RefFilter(refSet, refMetric!);
        var comparison = await experimentService.CompareByRefAsync(projectName, experimentName, setName, includeTagsStr, excludeTagsStr, cancellationToken, target, refFilter);

        var requestedFields = !string.IsNullOrEmpty(fields)
            ? fields
            : Request.Headers["X-Catalog-Fields"].ToString();
        Response.Headers["Vary"] = "X-Catalog-Fields";
        if (string.Equals(requestedFields, "compact", System.StringComparison.OrdinalIgnoreCase))
        {
            return Ok(comparison.ToCompact());
        }

        return Ok(comparison);
    }

    [HttpGet("{experimentName}/sets/{setName}")]
    public async Task<IActionResult> GetNamedSet(
        [FromServices] ExperimentService experimentService,
        [FromRoute, Required, ValidName, ValidProjectName] string projectName,
        [FromRoute, Required, ValidName, ValidExperimentName] string experimentName,
        [FromRoute, Required, ValidName] string setName,
        CancellationToken cancellationToken,
        [FromQuery(Name = "include-tags")] string includeTagsStr = "",
        [FromQuery(Name = "exclude-tags")] string excludeTagsStr = "",
        [FromQuery(Name = "metric-project"), ValidProjectName] string? metricProject = null,
        [FromQuery(Name = "fields")] string? fields = null)
    {
        if (string.Equals(fields, "chart", System.StringComparison.OrdinalIgnoreCase))
        {
            var chartResults = await experimentService.GetNamedSetForChartAsync(projectName, experimentName, setName, includeTagsStr, excludeTagsStr, cancellationToken, metricProject);
            return Ok(chartResults);
        }

        var results = await experimentService.GetNamedSetAsync(projectName, experimentName, setName, includeTagsStr, excludeTagsStr, cancellationToken, metricProject);
        return Ok(results);
    }

    [HttpGet("{experimentName}/download")]
    public async Task<IActionResult> Download(
        [FromServices] IStorageService storageService,
        [FromRoute, Required, ValidName, ValidProjectName] string projectName,
        [FromRoute, Required, ValidName, ValidExperimentName] string experimentName,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(projectName) || string.IsNullOrEmpty(experimentName))
        {
            return BadRequest("a project name and experiment name are required.");
        }

        var stream = await storageService.DownloadExperimentAsync(projectName, experimentName, cancellationToken);
        return File(stream, "application/x-ndjson", $"{experimentName}.jsonl");
    }

    [HttpPut("{experimentName}/optimize")]
    public async Task<IActionResult> Optimize(
        [FromServices] IStorageService storageService,
        [FromRoute, Required, ValidName, ValidProjectName] string projectName,
        [FromRoute, Required, ValidName, ValidExperimentName] string experimentName,
        CancellationToken cancellationToken)
    {
        await storageService.OptimizeExperimentAsync(projectName, experimentName, cancellationToken);
        return Ok();
    }
}
