using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VDCD.Entities.Entities;

namespace VDCD.DataAccess.Mapping
{
	public class UserRoleMap : IEntityTypeConfiguration<UserRole>
	{
		public void Configure(EntityTypeBuilder<UserRole> builder)
		{
			builder.ToTable("user_role");
			builder.HasKey(x => x.Id);
			builder.Property(x => x.Id).HasColumnName("id");
			builder.Property(x => x.UserId).HasColumnName("userid").IsRequired();
			builder.Property(x => x.RoleName).HasColumnName("rolename").IsRequired();
			builder.Property(x => x.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz");
		}
	}
}
