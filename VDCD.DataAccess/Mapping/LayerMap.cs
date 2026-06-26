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
	internal class LayerMap : IEntityTypeConfiguration<Layer>
	{
		public void Configure(EntityTypeBuilder<Layer> builder)
		{
			builder.ToTable("layers");
			builder.HasKey(x => x.Id);

			builder.Property(x => x.Id)
				   .HasColumnName("id");

			builder.Property(x => x.ProjectId)
				   .HasColumnName("project_id");

			builder.Property(x => x.Name)
				   .HasColumnName("name");

			builder.Property(x => x.Description)
				   .HasColumnName("description");

			builder.Property(x => x.LayerType)
				   .HasColumnName("layer_type")
				   .HasMaxLength(20);

			builder.Property(x => x.Srs)
				   .HasColumnName("srs")
				   .HasMaxLength(50)
				   .HasDefaultValue("EPSG:4326");
			builder.Property(x => x.GeomType) // Thêm mapping
		   .HasColumnName("geom_type")
		   .HasMaxLength(50);
			builder.Property(x => x.FileId) // Thêm mapping
		  .HasColumnName("file_id");
			builder.Property(x => x.FilePath)
				   .HasColumnName("filepath");
			builder.Property(x => x.Metadata)
				   .HasColumnName("metadata");
			builder.Property(x => x.Status)
				   .HasColumnName("status")
				   .HasMaxLength(255);
		}
	}
}
