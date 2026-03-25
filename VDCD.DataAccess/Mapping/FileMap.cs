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
	public class FileMap : IEntityTypeConfiguration<VDCD.Entities.Entities.File>
	{
		public void Configure(EntityTypeBuilder<VDCD.Entities.Entities.File> builder)
		{
			builder.ToTable("files");
			builder.HasKey(x => x.Id);

			builder.Property(x => x.Id)
				   .HasColumnName("id");

			builder.Property(x => x.ProjectId)
				   .HasColumnName("project_id");

			builder.Property(x => x.FileName)
				   .HasColumnName("file_name");

			builder.Property(x => x.FilePath)
				   .HasColumnName("file_path");

			builder.Property(x => x.FileType)
				   .HasColumnName("file_type")
				   .HasMaxLength(20);

			builder.Property(x => x.Status)
				   .HasColumnName("status")
				   .HasMaxLength(20)
				   .HasDefaultValue("uploaded");

		}
	}
}
