using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using VDCD.Business.IService;
using VDCD.Entities.Entities;

namespace VDCD.Areas.Admin.Controllers
{
	[Route("api/admin/[controller]")]
	[ApiController]
//	[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
	public class ProjectsController : Controller
	{
		private readonly IProjectService _projectService;
		public ProjectsController(IProjectService projectService)
		{
			_projectService = projectService;
		}
		[HttpPost]
		public async Task<IActionResult> Create(Project model)
		{
			try
			{
				var result = await _projectService.CreateAsync(model);
				return Ok(new { success = result, data = model });
			}
			catch (Exception ex)
			{
				return BadRequest(new { success = false, message = ex.Message });

			}
		}
		[HttpGet]
		public async Task<IActionResult> GetAll()
		{
			try
			{
				var data = await _projectService.GetAllAsync();
				return Ok(new { success = true, data });
			}
			catch (Exception ex)
			{
				return BadRequest(new { success = false, message = ex.Message });
			}
		}
	}
}
