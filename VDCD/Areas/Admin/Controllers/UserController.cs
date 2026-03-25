using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.IdentityModel.JsonWebTokens;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VDCD.Business.IService;
using VDCD.DataAccess;
using VDCD.Entities.DTO.Request;
using VDCD.Entities.Entities;
namespace VDCD.Areas.Admin.Controllers
{
	[Route("api/admin/[controller]")]
	[ApiController]
	[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
	public class UserController : ControllerBase
	{
		private readonly IUserService _userService;

		public UserController(IUserService userService)
		{
			_userService = userService;
		}

		[HttpGet("{id:int}")]
		public async Task<IActionResult> Get(int id)
		{
			var user = await _userService.GetAsync(id);
			if (user == null)
				return NotFound();

			return Ok(user);
		}

		[HttpPost]
		public async Task<IActionResult> Save([FromBody] UserSaveRequest dto)
		{
			if (dto == null)
				return BadRequest();

			try
			{
				var id = await _userService.SaveAsync(dto);
				if (dto.Id > 0)
					return Ok(new { id });
				return CreatedAtAction(nameof(Get), new { id }, new { id });
			}
			catch (KeyNotFoundException)
			{
				return NotFound();
			}
		}

		[HttpDelete("{id:int}")]
		public async Task<IActionResult> Delete(int id)
		{
			try
			{
				await _userService.DeleteAsync(id);
				return NoContent();
			}
			catch (KeyNotFoundException)
			{
				return NotFound();
			}
		}
	}
}
