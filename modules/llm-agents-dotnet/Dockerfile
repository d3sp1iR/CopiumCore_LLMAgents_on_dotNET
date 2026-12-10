FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG COPIUM_PROJECT=CopiumCore.Api
WORKDIR /src
COPY . .
RUN dotnet publish "modules/llm-agents-dotnet/src/${COPIUM_PROJECT}/${COPIUM_PROJECT}.csproj" -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl libsqlite3-0 \
    && ln -s "$(ldconfig -p | awk '/libsqlite3\.so\.0 / {print $NF; exit}')" /usr/local/lib/libsqlite3.so \
    && ldconfig \
    && rm -rf /var/lib/apt/lists/* \
    && install -d -o "$APP_UID" /app/data
COPY --from=build /app/publish .
COPY modules/llm-agents-dotnet/src/CopiumCore.Console/settings.example.json /app/console-settings.json
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet"]
CMD ["CopiumCore.Api.dll"]
