FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

# Copy solution và project files
COPY ["BaseBackend.sln", "./"]
COPY ["VDCD/VDCD.csproj", "VDCD/"]
COPY ["VDCD.Business/VDCD.Business.csproj", "VDCD.Business/"]
COPY ["VDCD.Entities/VDCD.Entities.csproj", "VDCD.Entities/"]
COPY ["VDCD.DataAccess/VDCD.DataAccess.csproj", "VDCD.DataAccess/"]
COPY ["VDCD.Worker/VDCD.Worker.csproj", "VDCD.Worker/"]

# Restore dependencies
RUN dotnet restore VDCD/VDCD.csproj

# Copy everything else
COPY . .

# Build và publish CHỈ project VDCD
RUN dotnet publish VDCD/VDCD.csproj -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app

COPY --from=build /app/publish .

EXPOSE 8080

ENV ASPNETCORE_URLS=http://+:8080

ENTRYPOINT ["dotnet", "VDCD.dll"]