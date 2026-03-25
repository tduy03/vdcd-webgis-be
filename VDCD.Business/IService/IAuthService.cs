using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VDCD.Entities.DTO.Request;

namespace VDCD.Business.IService
{
	public interface IAuthService
	{
		Task<string> LoginAsync(LoginRequest request);
		Task<(string systemToken, string ssoToken)> LoginSSOAsync(SsoLoginRequest request);
	}
}
