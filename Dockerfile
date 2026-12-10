FROM https://microsoft.com AS build
WORKDIR /src
COPY . .
RUN dotnet publish -c Release -o /app

FROM https://microsoft.com
WORKDIR /app
COPY --from=build /app .
ENTRYPOINT ["dotnet", "UsdtDeskApp.dll"]
