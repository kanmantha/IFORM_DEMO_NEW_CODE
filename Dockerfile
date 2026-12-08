# Render-friendly dashboard image (status/log viewer only).
# NOTE: The Playwright auto-apply bots require an interactive local desktop browser.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY JobApplyDashboard/JobApplyDashboard.csproj JobApplyDashboard/
RUN dotnet restore JobApplyDashboard/JobApplyDashboard.csproj
COPY . .
RUN dotnet publish JobApplyDashboard/JobApplyDashboard.csproj -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://0.0.0.0:${PORT}
EXPOSE 8080
ENTRYPOINT ["dotnet", "JobApplyDashboard.dll"]
