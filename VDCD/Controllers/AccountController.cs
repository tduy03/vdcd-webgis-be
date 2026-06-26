using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using VDCD.Business.Helper;
using VDCD.Business.IService;
using VDCD.Entities.DTO.Request;

namespace VDCD.Controllers
{
	[Route("api/[controller]")]
	[ApiController]
	public class AccountController : ControllerBase
	{
		private readonly IAuthService _authService;

		public AccountController(IAuthService authService)
		{
			_authService = authService;
		}

		[HttpPost("login")]
		public async Task<IActionResult> Login(LoginRequest request)
		{
			var token = await _authService.LoginAsync(request);

			return Ok(token);
		}

		[HttpGet("callback")]
		public async Task<IActionResult> Callback([FromQuery] string code)
		{
			var request = new SsoLoginRequest
			{
				Code = code,
				RedirectUri = "https://localhost:7196/api/account/callback"
			};

			var result = await _authService.LoginSSOAsync(request);

			// lưu token keycloak vào cookie
			Response.Cookies.Append("sso_token", result.ssoToken, new CookieOptions
			{
				HttpOnly = true,
				Secure = true,
				SameSite = SameSiteMode.Strict,
				Expires = DateTimeOffset.UtcNow.AddHours(1)
			});

			// chỉ trả token hệ thống
			return Ok(new
			{
				token = result.systemToken
			});
		}
	}
}
