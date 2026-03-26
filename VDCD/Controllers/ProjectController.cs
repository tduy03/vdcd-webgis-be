using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using VDCD.Business.IService;

namespace VDCD.Controllers
{
	[Route("api/[controller]")]
	[ApiController]
	public class ProjectController : ControllerBase
	{
		private readonly IProjectService _projectService;
		public ProjectController(IProjectService projectService)
		{
			_projectService = projectService;
		}
		[HttpGet("GetLayers/{id}")]
		public async Task<ActionResult> GetStatus(int id)
		{
			try
			{
				var response = await _projectService.GetInfoLayers(id); // Thay 1 bằng projectId thực tế
				return Ok(response);
			}
			catch (Exception ex)
			{
				return StatusCode(500, new { message = "Error retrieving project layers", error = ex.Message });
			}
		}
	}
}
