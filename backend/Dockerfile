FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY backend/ReferFlow.slnx ./backend/
COPY backend/src/ReferFlow.Domain/ReferFlow.Domain.csproj ./backend/src/ReferFlow.Domain/
COPY backend/src/ReferFlow.Application/ReferFlow.Application.csproj ./backend/src/ReferFlow.Application/
COPY backend/src/ReferFlow.Infrastructure/ReferFlow.Infrastructure.csproj ./backend/src/ReferFlow.Infrastructure/
COPY backend/src/ReferFlow.Api/ReferFlow.Api.csproj ./backend/src/ReferFlow.Api/

RUN dotnet restore backend/src/ReferFlow.Api/ReferFlow.Api.csproj /p:EnablePostgres=true

COPY backend/src ./backend/src
RUN dotnet publish backend/src/ReferFlow.Api/ReferFlow.Api.csproj -c Release -o /app/publish /p:EnablePostgres=true

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
EXPOSE 8080
ENV ASPNETCORE_URLS=http://+:8080
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "ReferFlow.Api.dll"]
