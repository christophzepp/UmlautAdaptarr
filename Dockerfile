FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY UmlautAdaptarr/UmlautAdaptarr.csproj UmlautAdaptarr/
COPY tests/CatalogChecks/CatalogChecks.csproj tests/CatalogChecks/
RUN dotnet restore tests/CatalogChecks/CatalogChecks.csproj
COPY UmlautAdaptarr/ UmlautAdaptarr/
COPY tests/CatalogChecks/ tests/CatalogChecks/
ARG SOURCE_REVISION
RUN dotnet publish tests/CatalogChecks/CatalogChecks.csproj -c Release --no-restore -p:SourceRevisionId="$SOURCE_REVISION" -o /checks \
    && dotnet /checks/CatalogChecks.dll \
    && dotnet publish UmlautAdaptarr/UmlautAdaptarr.csproj -c Release --no-restore -p:SourceRevisionId="$SOURCE_REVISION" -o /out \
    && test "$(sha256sum /out/UmlautAdaptarr.dll | cut -d' ' -f1)" = "$(sha256sum /checks/UmlautAdaptarr.dll | cut -d' ' -f1)"

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS catalog-checks
WORKDIR /checks
COPY --from=build /checks ./
ENTRYPOINT ["dotnet", "CatalogChecks.dll"]

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /out ./
ENTRYPOINT ["dotnet", "UmlautAdaptarr.dll"]
