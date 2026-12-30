# The task service. It needs nothing of DotFlow. From the top of the repository:
#   docker build -f process/Dockerfile -t approvals .
# Its commands work too, such as: docker run --rm approvals help

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.*.props .editorconfig stylecop.json* ./
COPY process process
RUN --mount=type=cache,id=nuget,target=/root/.nuget/packages \
    dotnet publish process/Processes.Api -c Release -o /app --nologo -v q

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
# For SQLite. With Postgres it stays empty.
RUN mkdir /data && chown $APP_UID /data
ENV Database__File=/data/processes.db
VOLUME /data
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Processes.Api.dll"]
