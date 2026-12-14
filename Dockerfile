FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY app/ ./
RUN mkdir -p /data && chown "$APP_UID":"$APP_UID" /data && chmod 700 /data
ENV Filing__Mode=SimulationOnly Filing__Profile=/run/secrets/operator.json Filing__Database=/data/ledger.db \
    ASPNETCORE_URLS=https://+:8443 ASPNETCORE_HTTP_PORTS="" \
    ASPNETCORE_Kestrel__Certificates__Default__Path=/run/secrets/server.crt \
    ASPNETCORE_Kestrel__Certificates__Default__KeyPath=/run/secrets/server.key
EXPOSE 8443
USER $APP_UID
ENTRYPOINT ["dotnet", "CSweet.TaxFilingService.dll"]
