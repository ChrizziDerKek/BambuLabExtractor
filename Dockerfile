FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /code
COPY src/BambuLabExtractor.csproj src/packages.lock.json ./src/
RUN dotnet restore src --locked-mode
COPY src/ ./src/
RUN dotnet publish src -c Release --no-restore -o /publish -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/runtime:8.0
WORKDIR /app
COPY --from=build /publish/ ./
ENV BAMBU_DATA_DIR=/state
USER 1654:1654
ENTRYPOINT ["dotnet","BambuLabExtractor.dll"]
CMD ["help"]
