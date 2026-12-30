# DotFlow: the server and the designer. From the top of the repository:
#   docker build --target dotflow -t dotflow .
#   docker build --target designer -t dotflow-designer .
# To try them together with approvals: docker compose -f process/compose.yaml up

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS source
WORKDIR /src
COPY . .

FROM source AS build-dotflow
RUN --mount=type=cache,id=nuget,target=/root/.nuget/packages \
    dotnet publish Workflow.Api -c Release -o /app --nologo -v q

FROM source AS build-designer
RUN --mount=type=cache,id=nuget,target=/root/.nuget/packages \
    dotnet publish Workflow.UI/Workflow.UI -c Release -o /app --nologo -v q

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS designer
WORKDIR /app
COPY --from=build-designer /app .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Workflow.UI.dll"]

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS dotflow
WORKDIR /app
COPY --from=build-dotflow /app .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Workflow.Api.dll"]
