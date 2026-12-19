# Анализ проекта `Ant0nRocket.Lib.Dodb`

Дата анализа: 2026-12-05. Анализ статический (чтение исходников и сравнение с `README`, тестами и `.csproj`); сборка/тесты не запускались, зависимость `Ant0nRocket.Lib` (`..\..\Ant0nRocket.Lib\Ant0nRocket.Lib\Ant0nRocket.Lib.csproj`, sibling-репозиторий вне `.sln`) читалась для проверки вызываемых методов.

## Что это

.NET 8 библиотека «document-oriented database» (DODB). Единственный ключевой тип — `public static class Dodb` (`Ant0nRocket.Lib.Dodb/Dodb.cs`). Любое изменение данных оборачивается в `Document` (`Models/Document.cs`) с `PayloadJson` + `PayloadTypeName`, опциональной цепочкой `RequiredDocumentId`, `UserId`, `DateCreatedUtc`. `Dodb.PushDto`/`PushDtoAsync` валидируют DTO, в транзакции вызывают внешний `DtoPayloadHandler`, сохраняют `Document`, отдают `GrDtoPushSuccess`/`GrDtoPushFailed`. Есть синхронизация `Document` в файлы `yyyyMMdd/{ticks}_{Type}_{Id}.json` (`SyncDocuments`/`SyncDocumentsAsync`). `DtoOf<T>`, `DtoPayloadBase`, `IPayload`, `IValidateablePayload`, `ValidateEachElementAttribute`, `DtoValidator`. `DodbContextBase`. `NewtonsoftJsonSerializer`. `DocCache`.

## Ошибки (по убыванию значимости)

### Реальные баги

1. **Остаточный отладочный код с путём к чужому проекту** — `Dodb.cs`, в `ImportDocsForDate`, ~строки 571–574:
   ```csharp
   if (filePath == "C:\\Sources\\EkChuaj\\EkChuaj.Gui.Wpf\\bin\\Debug\\net8.0-windows10.0.19041.0\\Sync\\20251013\\638959479271979333_PldCrUpdateItem_4fd338d7-51e0-4175-b15b-97d9fc5c8c80.json")
   {
       var a = filePath + "a";
   }
   ```
   Хардкод абсолютного пути к другому решению `EkChuaj`, no-op, не влияет на логику, но должно быть удалено. Соседние закомментированные блоки и `//return; чтобы дальнейший код не исполнялся` — тоже мусор.

2. **`CancellationToken` в синхронизации не работает** — `Dodb.SyncDocumentsAsync` / `SyncDocuments` / `PerformSyncDocumentsIteration` / `ExportDocsForDate` / `ImportDocsForDate` принимают `CancellationToken? cancellationToken = default`, но:
   - `CheckIsCancellationRequested` вызывается только в **закомментированном** коде (`Stage6_ExportDocuments` / `Stage7_ImportDocuments`);
   - `PerformSyncDocumentsIteration` не проверяет токен в цикле `while`;
   - `ExportDocsForDate` и `ImportDocsForDate` принимают `cancellationToken`, но не используют его;
   - `SyncDocumentsAsync` оборачивает синхронный `SyncDocuments` в `Task.Run` **без** передачи `CancellationToken` в `Task.Run`;
   - `CancellationToken?` (nullable) вместо `CancellationToken`.
   Отмена фактически не прекращает работу. Либо убрать параметр, либо вызывать `CheckIsCancellationRequested` в циклах и пробрасывать токен.

3. **`PushDto` не гарантирует `GrDtoPushFailed` на ошибки БД** — `Dodb.cs`, `PushDto`:
   - `validator.Validate()`, `GetDbContext()`, `dbContext.Database.BeginTransaction()`, `dbContext.Documents.Any(...)`, `dbContext.Documents.Any(d => d.Id == dto.RequiredDocumentId)` — **вне `try`**;
   - `try/catch` охватывает только `PushDtoObject` + `SaveChanges` + `transaction.Commit()`.
   `GrPushFailReason.DatabaseError` возвращается только для исключений внутри `try`. Любая ошибка соединения/транзакции/запроса или `MissingMemberException`/`ArgumentException` из `DtoValidator.Validate`/`PushDtoObject` (`GetPropertyValue`, `Payload` getter) пробрасывается вызывающему. `PushDtoAsync` не ловит исключения (только `finally ReleaseMutex`). `SyncDocumentsAsync`/`SyncDocuments` тем более. Если контракт — `IGatewayResponse`, нужно обернуть всю `PushDto` в `try` и возвращать `GrDtoPushFailed { Reason = DatabaseError / ... }`.

4. **`RequiredDocumentId` не нормализуется** — `PushDto` считает `dto.RequiredDocumentId == default || dto.RequiredDocumentId == Guid.Empty` отсутствием обязательного документа (`Guid?` + `Guid.Empty`; `default` для `Guid?` — `null`, `== Guid.Empty` избыточно/запутанно), но `PushDtoObject` сохраняет `RequiredDocumentId = dto.RequiredDocumentId` как есть. Для первого документа `Guid.Empty` останется `Guid.Empty`, а не `null`, в `Document.RequiredDocumentId`. `DodbContextBase` не запрещает `Guid.Empty`, не настраивает `Document.RequiredDocument`, не снимает nav-свойство. При конвенциях EF Core (nav `RequiredDocument` + `RequiredDocumentId`, self-reference `RequiredDocumentId -> Documents.Id`, точный вид модели не верифицировался `dotnet ef`) `Guid.Empty` может дать битую self-FK и/или рассинхрон с app-проверкой. Минимум — приводить `null`/`Guid.Empty` к `null` перед сохранением и явно конфигурировать модель.

5. **`DtoValidator`: `UserId` не обязателен на практике** — `DtoBase.UserId` — `Guid?`, default `null`; проверка `if (dto.UserId == Guid.Empty)`. Для `Guid?`, `null == Guid.Empty` → `false`. Сообщение `"UserId is default"`, но `null` (а оно `default` для `Guid?`) не отвергается. Тест `T001.T007_ValidationOfLists` работает без `UserId`. Если цель — требовать `UserId`, нужно `!dto.UserId.HasValue || dto.UserId.Value == Guid.Empty`. Если `UserId` опционален — сообщение/проверка `Guid.Empty` vs `null` прояснить. `dto.Id == Guid.Empty` (`Id` — `Guid`, не `Guid?`) корректно.

6. **`DateCreatedUtc` не гарантированно UTC** — `DtoBase.DateCreatedUtc` default `DateTime.UtcNow`, но `set` открыт; `DtoValidator` не проверяет `DateTime.Kind`; `PushDtoObject` кладёт `dto.DateCreatedUtc` в `Document.DateCreatedUtc` без приведения; `Document.DateCreatedUtc` помечен `[Required]`, но «Timestamp (UTC)» — только комментарий. `DateTime.Now` сохранится как есть. Тест `T001.T003_2` сам ставит `DateCreatedUtc = DateTime.Now`. Синхронизация группирует по UTC-дню (`DocCache`, `PerformSyncDocumentsIteration`, `ExportDocsForDate`), поэтому локальное время ломает `yyyyMMdd`, имена файлов, `HasDocs`. Минимум — `DtoValidator`: `DateCreatedUtc.Kind == DateTimeKind.Utc` (или `ToUniversalTime()`).

7. **`StartOfTheDay` (в `Ant0nRocket.Lib`) не конвертирует временную зону и дефолт `DateTimeKind.Local`** — `DateTimeExtension.StartOfTheDay(this DateTime, DateTimeKind = DateTimeKind.Local)` строит `new DateTime(y,m,d,0,0,0,kind)` из **существующих** `Year/Month/Day`, не `ToUniversalTime`. `DocCache`:
   - `AddToCache`: `dateCreatedUtc.StartOfTheDay()` (Local-kind);
   - `HasDocs`: `dateTime.StartOfTheDay(DateTimeKind.Utc)`;
   - `GetDocs`: `dateTimeUtc.StartOfTheDay()` (Local-kind);
   `Dodb` `workDate.StartOfTheDay()` + `DateTime.UtcNow`; `workDate.StartOfTheDay(dateTimeKind: Utc)`; `EndOfTheDay(... Utc)`. `DateTime.Equals` игнорирует `Kind` (проверено: `Local`/`Utc` с одинаковыми ticks равны, `Dictionary<DateTime,...>` находит ключ), поэтому «случайно» работает, **если** `DateCreatedUtc` уже UTC и `DateTimeKind` не влияет на `ticks`. Но из-за (#6) локальное `DateTime.Now` сдвинет день. Используйте `StartOfTheDay(DateTimeKind.Utc)` везде, единый kind, и храните UTC. `d2` в `ExportDocsForDate` вычисляется и не используется.

8. **`NewtonsoftJsonSerializer.Deserialize` глушит ошибки и подменяет пустым объектом** — `Serialization/NewtonsoftJsonSerializer.cs`:
   - `JsonConvert.DeserializeObject(contents, type)` без настроек `TypeNameHandling`, `DateTimeZoneHandling`, `NullValueHandling`, `MissingMemberHandling`;
   - `instance == null` + `throwExceptions` → `throw new InvalidOperationException`, попадает в `catch`, перебрасывается `new Exception("See inner exception", ex)`;
   - `catch` + `!throwExceptions` → `return Activator.CreateInstance(type)!` (**пустой экземпляр**, не `null`); `Activator.CreateInstance(type)` вне `try`. `T` `where T : class, new()`, но `Type`-перегрузка не гарантирует `new()`/не-`abstract`/non-public. `Deserialize<T>` `(T)Deserialize(...)`.
   `Dodb.ImportDocsForDate` использует `TryReadFromFile<Document>(filePath, createInstanceOnError: false)`, затем `document == default`, но **валидный JSON `{}`** десериализуется в не-null `Document` с `null` полями (`PayloadJson`, `PayloadTypeName`, `Id` по умолчанию `Guid.Empty`, …) и **не** отфильтровывается. `document.PayloadTypeName!` может быть `null`.

9. **`ImportDocsForDate` не изолирует ошибки по файлам и не проверяет поля `Document`** — нет `try/catch` вокруг чтения/десериализации/`PushDto`. Один повреждённый/частичный/`{}` файл, попавший под `FILENAME_PATTERN`, может:
   - `ReflectionUtils.FindType(document.PayloadTypeName!)` с `null` → `__dictName2Type.ContainsKey(null)` → `ArgumentNullException` (`FindType` не проверяет `null`, `__dictName2Type` `Dictionary<string,Type>`); проверка `payloadType == null` не спасает;
   - `document.PayloadJson!` `null` → `JsonConvert.DeserializeObject(null, type)` / `NewtonsoftJsonSerializer` `throwExceptions: true` → исключение;
   - `PushDto(dto)` бросить (см. #3);
   и оборвать всю синхронизацию. `document == default` не достаточно. `Stage7_ImportDocuments` (закомментирован) `TryReadFromFile<Document>(..., true)` + `document!.Id`, `FindType(null)`, `document.PayloadJson!`. В `Stage7` `document` не null из-за `createInstanceOnError=true`, но `PayloadTypeName`/`PayloadJson` всё равно. `Logger.LogFatal($"UNKNOWN PUSH RESULT '{pushResult.GetType().Name}");` — не закрыта `}` в строке.

10. **`FILENAME_PATTERN` слишком строгий + применяется к полному `filePath`** — `ImportDocsForDate` / `Stage3_GetExportedDocumentsIdAndPathDict`:
    - `(?<Tickes>\d{18,})` — требует ≥18 цифр `DateTime.Ticks`. `DateTime.Ticks` может быть `0`, `<10^18` (напр. `DateTime.MinValue`, старые даты, `DateCreatedUtc` не обязательно UTC, см. #6); экспортированный файл `0_Type_Guid.json` не импортируется;
    - `(?<Type>[A-Za-z]+)` — только буквы. `PayloadTypeName.FromLatest('.')` (`Ant0nRocket.Lib`) берёт последний сегмент после `.`. C#-имена классов могут содержать цифры и `_`. Пейлоад `Pld2Foo`, `My_Payload`, `Foo2` → экспортируется, но regex не матчит → `continue`, `Logger.LogWarning`. Использовать `[A-Za-z0-9_]+` или `.+?`, и снимать `Path.GetFileName(filePath)`. `Type` захватывается, но не используется (реальный `PayloadTypeName` читается из JSON).
    - `\d{18,}` + `\d` для `long.Ticks`. `DateTime.Ticks` `long`. ok для современных дат, но не гарантировано.
    - матч по `filePath` может словить цифры/GUID в имени директории; `Regex.Match` без `RegexOptions.Compiled`, без `Timeout`. 

11. **`ImportDocsForDate`: `RequiredDocumentNotExists` не ретраится; порядок не гарантирован** — `PushDto` требует, чтобы `RequiredDocumentId` уже существовал. `ImportDocsForDate` обходит `Directory.GetFiles(workDirPath)` **без сортировки**; `PopulateDocsCache` читает `dbContext.Documents` **без `OrderBy`**; `ExportDocsForDate` использует порядок `DocCache`. `errorsCount` инкрементируется, но **не используется**; закомментирован retry-цикл. `RequiredDocumentNotExists` → `continue`, документ пропускается. `PushDto` также `OrderByDescending(DateCreatedUtc)` для `CreateDto`, не topological. Синхронизация в пустую БД может не импортировать зависимые документы. Минимум: сортировать по имени файла (`ticks` в начале) / `DateCreatedUtc`, `OrderBy` в `PopulateDocsCache`, retry-проход для `RequiredDocumentNotExists`, использовать `errorsCount`. T003-тест простой (2 дока) и не ловит.

12. **`ExportDocsForDate` + неатомарная запись + грубый `fileExists`** — `fileExists` = любой файл в `workDirPath`, у которого `filePath.IndexOf(docInfo.Id.ToString(), InvariantCultureIgnoreCase) > -1` (не обязательно `.json`, не точное имя); `if (fileExists) continue;`. `File.WriteAllText(exportFilePath, json)` без temp-файла + `File.Move`, без `FileMode.CreateNew`, без проверки после записи. Частично записанный/повреждённый файл с `Id` в имени → `fileExists=true`, повторный экспорт пропускается, импорт падает (см. #9). `Stage6_ExportDocuments` аналогично `File.WriteAllText`. `fileExists` проверяется до `File.Exists(exportFilePath)`. `fileExists` по `Id`, не по `PayloadTypeName`/тикам. `Document.AsJson`. 

13. **`PopulateDocsCache` делает лишний запрос + не задаёт порядок** — `docs` `IQueryable`, `foreach`, затем `Logger.LogTrace(... docs.Count())`. `Count()` на `IQueryable` выполняет второй `SELECT COUNT`. Можно `.ToList()`. `docsDateCache`-вставка зависит от порядка БД (см. #11). `_docCache.Reset()`. `docs` `AsNoTracking`. 

14. **Потокобезопасность и `Mutex`** — `_docCache` (`Dictionary<Guid,DocInfo>` + `Dictionary<DateTime,List<DocInfo>>`) мутируется без `lock`; `DocCache.AddToCache` не потокобезопасен. `_isInitialized`, `_docCache`, `_getDbContextHandler`, `_dtoPayloadHandler`, `_getPasswordHashHandler`, `_payloadType_Id_Cache`, `mutexForPushDto`. `Dodb.PushDto` (синхронный) **не** сериализуется; `mutexForPushDto` берётся только в `PushDtoAsync` / `SyncDocumentsAsync`. `SyncDocuments` (sync) не блокирует. Конкурентные `PushDto` могут обе пройти `Any`-проверки (`DocumentExists`, `RequiredDocumentNotExists`, first-doc) и гонять `SaveChanges`; БД PK/unique поймает `DocumentExists`, но `RequiredDocument`-гонки и `_docCache`-гонки остаются. `mutexForPushDto` — `Mutex` (thread-affinity, `WaitOne()` без timeout, `ReleaseMutex`, не `readonly`, подавление `IDE0044` в `GlobalSuppressions`, не `IDisposable`), хотя `PushDtoAsync`/`SyncDocumentsAsync` синхронны внутри `Task.Run`. Проще `lock`/`SemaphoreSlim`. В `SyncDocuments` `PushDto` вызывается **внутри** mutex (`SyncDocumentsAsync`) и `_docCache` уже под защитой, но `PushDto` сам ничего не знает о mutex; `OnDatabaseVersionUpdate` `Task.Run` может выполниться конкурентно/reentrantly. `_docCache` `PopulateDocsCache` + `AddToCache`. 

15. **`PushDtoAsync`/`SyncDocumentsAsync` `Task.Run` + `Mutex`, без `ConfigureAwait`, `CancellationToken` не для outer** — `PushDtoAsync => await Task.Run(() => { mutex.WaitOne(); try { return PushDto(dto); } finally { mutex.ReleaseMutex(); } });`. Нет async-операций внутри `PushDto` (EF Core sync). `WaitOne` блокирует thread-pool поток. `SyncDocumentsAsync` аналогично. `CancellationToken` (см. #2). `await Task.Run` без `.ConfigureAwait(false)`. `OnDatabaseVersionUpdate?.Invoke(...)` в отдельном `Task.Run`, `sender=null`, `try/catch`, но fire-and-forget — порядок не гарантирован, `PushDtoAsync` может вернуться до события. `OnDatabaseVersionUpdate` `EventHandler<long>`, `dto.DateCreatedUtc.Ticks`, не «database version»; `DateCreatedUtc` задаётся вызывающим. 

16. **`DtoOf<T>` требует `IPayload`, но не объявляет это** — `public class DtoOf<T> : DtoBase where T : class, new()`. `Payload` setter: `if (value is IPayload payload) payload.RegisterCarrier(this); else throw new ArgumentException("value must be of type IPayload");`. Конструктор `Payload = new();` (для `T != object`) **тоже** требует `IPayload` → `new DtoOf<MyPoco>()` компилируется, но бросает `ArgumentException` в рантайме. XML-doc `DtoOf<T>`: «Replace T with any POCO-class». `Dodb.CreateDto<T> where T : class, new()`. `Dodb.CreateDto` XML: «Only IPayload classes valid for T», но без `where T : IPayload`. `Dodb.PushDto(DtoBase)`. `PushDtoObject` не проверяет `IPayload`. `DtoValidator` `dtoPayload is IValidateablePayload`. `PayloadJson` сериализуется как объект. Но синхронизация `DtoOf<object>.Payload = ...` (`value is IPayload`) и `ReflectionUtils.FindType(document.PayloadTypeName)` + `JsonConvert.DeserializeObject(..., payloadType)` требуют `IPayload` для `DtoOf<object>`-импорта. Либо `where T : class, IPayload, new()`, либо убрать `IPayload`-требование из setter, либо унифицировать. `DtoOf<object>` специальный `_payload = new object();`, но setter `value is IPayload`. `DtoOf<object>` `Payload` returns `object`. `PushDto` не требует `IPayload`. 

17. **`DtoPayloadBase.__CarrierId` и `_dtoCarrier`** — `[JsonIgnore]` это `Newtonsoft.Json.JsonIgnore`, не `System.Text.Json.JsonIgnore`. `__CarrierId` `[JsonIgnore]`. `_dtoCarrier` поле (не свойство), Newtonsoft по умолчанию не сериализует поля; `DtoOf<object>`. `Dodb.Initialize` регистрирует `NewtonsoftJsonSerializer`. `AsJson` (`Ant0nRocket.Lib.ObjectExtensions.AsJson`) использует `JsonSerialization.GetJsonSerializer()`, а `Dodb.Initialize` `Ant0nRocketLibConfig.RegisterJsonSerializer(...)` → `JsonSerialization.RegisterJsonSerializer`. `Ant0nRocketLibConfig.GetJsonSerializer()`. `AsJson`. Если `AsJson` вызывается до `Dodb.Initialize`, `JsonStandardSerializer` (System.Text.Json) и `[Newtonsoft.Json.JsonIgnore]` не учитывается. `__CarrierId`. В `PushDtoObject` `_dtoPayloadHandler`... `_isInitialized`. `PushDto`. `DtoPayloadBase`. `JsonIgnore`. Минимум `using JsonIgnore = Newtonsoft.Json.JsonIgnore`. 

18. **`ValidateEachElementAttribute` аккумулирует `validationResults`** — `protected readonly List<ValidationResult> validationResults`, не очищается, передаётся в `Validator.TryValidateObject(item, validationContext, validationResults, true)`, не thread-safe; `validationResults` не влияет на возвращаемый `isValid`, но растёт. `value as IEnumerable` — `string` тоже `IEnumerable`; `null` → `return true`. `isValid &= isItemValid;` не short-circuit. `ValidationContext(item)` без `ServiceProvider`. 

19. **`DtoValidator` `Validator.TryValidateObject` не валидирует вложенные объекты** — `ValidateWithContext(dtoPayload)`, `ValidateWithContext(payloadValue)`, `ValidateEachElement`. Плоские свойства. Вложенные POCO с data-annotations не проверяются рекурсивно (кроме `ValidateEachElement` для коллекций). `payloadValue = dtoPayload.GetPropertyValue("Value")` в `try/catch {}` — ловит **всё**, включая исключения геттера `Value`. `dto.GetPropertyValue("Payload")` не в `try`. `Payload` getter `_payload ?? throw new NullReferenceException`. `MissingMemberException`. `dtoPayload` `null`. `ValidationContext`. 

20. **`_getPasswordHashHandler` мёртвый и не подключаемый** — `public delegate string GetPasswordHashHandler(string plainPassword);`. `private static GetPasswordHashHandler _getPasswordHashHandler = DefaultPasswordHashHandler;`. `DefaultPasswordHashHandler => plainPassword.ComputeSHA256Hash().ToHexString();`. `internal static GetPasswordHashHandler GetPasswordHashHandler() => _getPasswordHashHandler ?? throw new ApplicationException(ERROR_GETTING_PASSWORD_HASHER);`. `_getPasswordHashHandler` **никогда не присваивается** кроме инициализации; `null` невозможен; `?? throw` мёртв; нет `Register...`/`Initialize`-параметра; `GetPasswordHashHandler` **нигде не вызывается** в библиотеке. `Dodb.PushDto` не хеширует пароли; `PldCreateUser.PasswordHash`. `DefaultPasswordHashHandler` — **unsalted SHA-256** (`ComputeSHA256Hash`). `ERROR_GETTING_PASSWORD_HASHER`. Если не используется — убрать; если нужно — сделать публичной регистрацию и `GetPasswordHashHandler`, и не дефолтить на unsalted SHA-256. 

21. **`Dodb.Initialize` side effects + null checks** — `if (_isInitialized) return;`. `Ant0nRocketLibConfig.RegisterJsonSerializer(new NewtonsoftJsonSerializer());` **перед** `_getDbContextHandler = getDbContextHandler ?? throw new NullReferenceException(...)` и `_dtoPayloadHandler = dtoPayloadHandler ?? throw ...`. `_isInitialized = true` в конце. Если аргумент `null`, `JsonSerialization` уже заменён, `_isInitialized` не выставлен, но `_getDbContextHandler`/`_dtoPayloadHandler` частично. `NullReferenceException` вместо `ArgumentNullException`. `_isInitialized` не сбрасывается. `_payloadType_Id_Cache`. `_dtoPayloadHandler` `TryHandleDtoPayloadExternally` проверяет `!= null`, но `Initialize` требует. `Dodb.PushDto` `_isInitialized`, но **`SyncDocuments`/`SyncDocumentsAsync` не проверяют `_isInitialized`**; `PopulateDocsCache` `GetDbContext` бросит `ERROR_GETTING_DBCONTEXT`, не `ERROR_NOT_INITIALIZED`. `ERROR_IPAYLOADS_REG_FAILED`. `RegisterKnownPayloadTypes`. 

22. **`_payloadType_Id_Cache` и `ERROR_IPAYLOADS_REG_FAILED` мёртвые** — `_payloadType_Id_Cache` `Dictionary<string,int>`, не используется. `ERROR_IPAYLOADS_REG_FAILED`. `_payloadType_Id_Cache`. `RecreateDatabase` doc «Known payload types will be recalculated», но нет регистрации и `_docCache.Reset` не вызывается. `_docCache`. `RecreateDatabase` `#if DEBUG`, `EnsureDeleted/EnsureCreated`, `_isInitialized`. 

23. **`DocCache` kind/timezone + вставка + `_docCache.AddToCache`** — (см. #7, #11, #14). `AddToCache` `if (docsIdCache.ContainsKey(docId)) return;`. `Reset`. `IsEmpty`. `GetDocs`. `HasDocs`. `StartOfTheDay()`. `_docCache`. 

24. **`SyncDocuments` `syncDocumentsDirectoryPath` null check без `return`** — `if (syncDocumentsDirectoryPath == default) { Logger.LogError(...); } else { ... }`. `default` для `string` — `null`; `string` non-nullable. `null` → лог, ничего. `string.Empty` → `else`, `FileSystemUtils.TouchDirectory("")`, `Path.Combine("", ...)`. `syncDepthDays` int, нет проверки `<0`, `syncDepthDays * -1`. `SyncDocumentsAsync`. 

25. **`CreateDto` latest-doc + `RequiredDocumentId`** — `OrderByDescending(d => d.DateCreatedUtc).Select(d => d.Id).FirstOrDefault()`. `Guid?`. `RequiredDocumentId = latestDocumentId`. `latestDocumentId != default`. `RequiredDocumentId`. `Guid.Empty`. Если `FirstOrDefault` `Guid.Empty` (нет документов) → `latestDocumentId == default` (`Guid.Empty`), не устанавливается → `RequiredDocumentId=null`. ОК. Но «latest» по `DateCreatedUtc`, не по цепочке `RequiredDocumentId`; при одинаковых `DateCreatedUtc` `FirstOrDefault` недетерминирован; нет `OrderBy(Id)`. `PushDto` требует только существование, не что это tip. `CreateDto` открывает `DodbContextBase`, затем `PushDto` другой — гонка. `_isInitialized`. 

26. **`DodbContextBase` модель** — `public DbSet<Document> Documents { get; set; }` без `= null!` (CS8618). `PayloadJson [Required] string?`, `PayloadTypeName [Required] string?`. `OnModelCreating` `HasIndex(PayloadTypeName).IsUnique(false)`, не `base.OnModelCreating`. `Document.RequiredDocument` не `[NotMapped]`, не `Ignore`, не `HasForeignKey`. `Document.RequiredDocumentId`. `EntityBase.Document [ForeignKey("Document")] DocumentRefId`. `EntityBase`. Нет индекса на `DateCreatedUtc`, `RequiredDocumentId`, `UserId`. Нет `ModelBuilder` для `Guid`. 

27. **`PushDto` `_docCache`, `_docCache.AddToCache` + `OnDatabaseVersionUpdate` + `transaction`** — `transaction?.Commit()` (`transaction` не `null`); `dbContext?.` в `catch` (не `null`); `transaction` не `Rollback()` явно (dispose откатит); `catch` возвращает `GrDtoPushFailed`, не перебрасывает. `PushDto` `_docCache.AddToCache`. `_docCache`. `PushDto` `_dtoPayloadHandler`. `using var transaction = dbContext.Database.BeginTransaction();`. `_isInitialized`. 

28. **`SkipDocumentCreation` / `PayloadHandlerNotFound`** — `GrDtoPushSuccess.SkipDocumentCreation` закомментирован; `PushDtoObject` `//if (dtoHandleResponse is GrDtoPushSuccess success && success.SkipDocumentCreation) return dtoHandleResponse;`. `Document` **всегда** добавляется `dbContext.Documents.Add(document)`, но сохраняется только если `pushResult is GrDtoPushSuccess`. `_dtoPayloadHandler` возвращающий `GrDtoPushSuccess` не может пропустить создание `Document`. `GrDtoPushFailed` → не сохраняется. `PayloadHandlerNotFound`. `GrPushFailReason`. 

29. **`DtoOf<T>.Payload` null/`RegisterCarrier` + `DtoPayloadBase`** — `get => _payload ?? throw new NullReferenceException(...)`; `set => _payload = value ?? throw new ArgumentNullException(...)`. `RegisterCarrier(this)`. `_dtoCarrier`. `__CarrierId`. `DtoPayloadBase`. 

30. **`GrDtoPushFailed`** — `Dto` setter `try { payloadInstance = _dto?.GetPropertyValue("Payload"); DtoPayloadTypeName = payloadInstance?.GetType().Name; } catch { DtoPayloadTypeName = "Empty"; }`. `DtoPayloadTypeName`. `_dto==null` → `DtoPayloadTypeName=null`, не `"Empty"`. `catch`. `DtoId`. `Messages`. `Reason`. `DtoBase`. `IPayload`. `GetCarrier`. `GrDtoPushFailed(IPayload...)`. `GrDtoPushFailed(DtoBase...)`. `GrDtoPushSuccess`. 

### Мёртвый код / закомментированные блоки

- `Dodb.cs` `ImportDocsForDate` hardcoded `if (filePath == "C:\\Sources\\EkChuaj\\...") { var a = filePath + "a"; }`.
- `Dodb.cs` `PerformSyncDocumentsIteration`: весь `Stage1_..Stage7` закомментирован, `//return;`, `//using var dbContext`, `//var exportFromDate`, `//Logger...`, `//CheckIsCancellationRequested`, `//var knownDocumentIds`, `//var exportedDocumentsIdAndPathDict`, `//var documentIdsToExportList`, `//var documentIdAndPathToImportDict`, `//Stage6_ExportDocuments`, `//Stage7_ImportDocuments`, `// чтобы дальнейший код не исполнялся`. `ImportDocsForDate` `errorsCount` retry закомментирован. `_docCache` `//if (!_docCache.IsEmpty) return;`. `PopulateDocsCache`. 
- `GrDtoPushSuccess` `SkipDocumentCreation` закомментирован. `PushDtoObject` `SkipDocumentCreation`. 
- `Dodb.PushDtoObject` `//if (dtoHandleResponse is GrDtoPushSuccess...`. 
- `Ant0nRocket.Lib.ObjectExtensions.AsJson` закомментированные `JsonSerializer.Serialize` / `Ant0nRocketLibConfig.GetJsonSerializer`. `Ant0nRocket.Lib.FileSystemUtils` `//_logger...`, `//_logger.LogException`. (это в зависимости, не в этом репо.)
- `GlobalSuppressions` `IDE0044`. 
- `_payloadType_Id_Cache`, `ERROR_IPAYLOADS_REG_FAILED`, `_getPasswordHashHandler`/`GetPasswordHashHandler`, `ERROR_GETTING_PASSWORD_HASHER`. 
- `_docCache.IsEmpty` not used in `PopulateDocsCache`. 
- `d2`, `errorsCount`, `_docCache`. 
- `<Folder Include="V2\" />` пустая папка. `Ant0nRocket.Lib.Dodb.sln`. 

### Проектные / тестовые замечания

- **`README.md`** — только заголовок `Ant0nRocket.Lib.Dodb`. Нет описания, `Initialize`, `DtoOf`, `IPayload`, `DtoPayloadHandler`, `DtoPayloadBase`, `IValidateablePayload`, `SyncDocuments`, `GrPushFailReason`, `GetPasswordHashHandler`, `DodbContextBase`, `RecreateDatabase`, примеры. 
- **XML-doc `Dodb` устарел** — `<code>DodbGateway.RegisterDbContextGetterFunc... DodbGateway.RegisterKnownPayloadTypes(); DodbGateway.RegisterDtoPayloadHandler...</code>`. Реально класс `Dodb`, `Dodb.Initialize(GetDbContextHandler, DtoPayloadHandler)`, нет `DodbGateway`, `RegisterKnownPayloadTypes`, `RegisterDtoPayloadHandler`, `RegisterDbContextGetterFunc`. `ERROR_IPAYLOADS_REG_FAILED`. 
- **`SyncDocumentsAsync`/`SyncDocuments` `<summary>` пустой.** `IValidateablePayload` «Action accepts». `GrPushFailReason.OtherReasons` «Reserved for on-top libraries. See». `ValidateEachElementAttribute` без `<summary>`. 
- **`.csproj`** `net8.0`, `ImplicitUsings`, `Nullable`. `Microsoft.EntityFrameworkCore 8.0.20`, `Newtonsoft.Json 13.0.4`. `ProjectReference ..\..\Ant0nRocket.Lib\Ant0nRocket.Lib\Ant0nRocket.Lib.csproj` — **sibling-репозиторий вне этого `.sln`**. `<Folder Include="V2\" />`. `PackageLicenseExpression Beerware`. `Version 8.2.2-preview`. `GenerateDocumentationFile`. `PostPackNugetDeploy` `nuget.exe add ... ../../.nuget_local_repo` (Windows `nuget.exe`, пишет вне проекта, `PackageId`, `$(OutputPath)..`). `PackageProjectUrl`. 
- **Тест-проект**: `net8.0`, `Microsoft.EntityFrameworkCore.Sqlite 9.0.9` (библиотека на EF Core **8.0.20**; NuGet поднимет `Microsoft.EntityFrameworkCore` до 9.0.9 в тесте; версии не согласованы), `Microsoft.NET.Test.Sdk 17.14.1`, `NUnit 4.4.0`, `NUnit3TestAdapter 5.1.0`, `coverlet.collector`. 
- **NUnit порядок тестов не гарантирован**, а `T000_Prepare.T001_RegisterGetterAndHandlers` должен вызвать `Dodb.Initialize`, `_isInitialized` static; `T001`/`T002`/`T003` полагаются на `T000`. `T003` `T008`→`T009` полагается на предыдущий тест и `_docCache`. `_isInitialized`. `NUnit` `Order`. `T000`. 
- **`TestDbContext`** `_databaseRecteated` (опечатка) `EnsureDeleted`/`EnsureCreated` один раз; `UseSqlite`; `EnableSensitiveDataLogging(true)`. `Users`. `OnModelCreating base`. `Ant0nRocketLibConfig.IsPortableMode`. `DodbTestsBase` `FileSystemUtils.Delete(BasicLogWritter.LogDirectory)`, `File.Delete`, `RemoveRange`, `EnsureDeleted`, `File.WriteAllText`, `Ant0nRocketLibConfig`. `Logger`. (тесты, не библиотека.)
- **`DodbTestsBase` `_isInitialized`.** 

### Безопасность / надёжность

- `NewtonsoftJsonSerializer` `JsonConvert.DeserializeObject` без `TypeNameHandling.None` явно (по умолчанию `None` в текущей версии, но явно не зафиксировано), без `MaxDepth`, `DateTimeZoneHandling`, `MissingMemberHandling`, `NullValueHandling`. `PayloadJson`. `Document.AsJson`. `FileSystemUtils.TryReadFromFile`. `Ant0nRocketLibConfig`. 
- `PayloadTypeName` `FullName`, `ReflectionUtils.FindType` + `Activator.CreateInstance`/`JsonConvert.DeserializeObject` по найденному `Type`. `FindType` обходит `AppDomain.CurrentDomain.GetAssemblies().GetTypes()`, кэширует один раз, **не ловит `ReflectionTypeLoadException`**, `typeFullName null`. `PayloadTypeName!`. Пейлоады должны быть `class,new`, `IPayload`. 
- `DefaultPasswordHashHandler` unsalted SHA-256 (но не используется, см. #20). 
- `_getDbContextHandler` возвращает `DodbContextBase`, `Dodb` `using var dbContext` **disposes** возвращённый контекст. Если consumer возвращает shared/singleton `DbContext`, `Dodb` его уничтожит. Не обозначено. `GetDbContextHandler`. `RecreateDatabase`. 
- `GetDbContext` `?? throw new ApplicationException(ERROR_GETTING_DBCONTEXT)`. 
- `DbContext.Database.EnsureDeleted/EnsureCreated` в `RecreateDatabase` (`#if DEBUG`), `TestDbContext`. 
- `_docCache`, `_isInitialized`. 

### Улучшения (помимо багов)

- Ввести `where T : class, IPayload, new()`, убрать `DtoOf<object>`-костыль для `T==object`, унифицировать `Payload`. 
- `PushDto`: весь поток в `try`, `Rollback` + `catch`, `GrPushFailReason`, `ArgumentException`. 
- Нормализовать `RequiredDocumentId` (`null`/`Guid.Empty`→`null`), `DateCreatedUtc.Kind=Utc`. 
- `DocCache`/`StartOfTheDay`: `DateTimeKind.Utc`, `ToUniversalTime`, единый kind, `OrderBy`. 
- `ImportDocsForDate`: `try/catch` per file, проверка `Document.PayloadJson`/`PayloadTypeName`, `Path.GetFileName`, regex `[A-Za-z0-9_]+`, sort, retry `RequiredDocumentNotExists`, `errorsCount`. 
- Атомарная запись sync-файлов; `fileExists` по точному имени/`.json`. 
- `CancellationToken` реально; `lock`/`SemaphoreSlim`; `ConfigureAwait(false)`. 
- `OnDatabaseVersionUpdate`: `sender`, не `DateCreatedUtc.Ticks`, await/event ordering. 
- `DodbContextBase`: `= null!`, `Ignore RequiredDocument`, `HasForeignKey`, индексы, `base.OnModelCreating`. 
- `_payloadType_Id_Cache`, `ERROR_IPAYLOADS_REG_FAILED`, `_getPasswordHashHandler`, `SkipDocumentCreation`, `d2`, `errorsCount`. 
- `ValidateEachElementAttribute`: `validationResults.Clear()`, thread-safe, `lock`, exclude `string`, `ValidationContext`. 
- `NewtonsoftJsonSerializer`: `throwExceptions`, не `Activator.CreateInstance`, `JsonSerializerSettings`. 
- README + XML-doc. 
- `PostPackNugetDeploy`: `nuget.exe`, `../../.nuget_local_repo`, `<Folder V2>`. 
- Согласовать EF Core версии (8.0.20 vs Sqlite 9.0.9). 

## Краткий вывод

Библиотека работает для простого сценария (`Dodb.Initialize` → `CreateDto`/`DtoOf<T>` → `PushDto`/`PushDtoAsync` → `DtoPayloadHandler` → `Document`, тесты `T000`–`T003`), но `Dodb.cs` содержит остаточный хардкод пути к `EkChuaj`, большие закомментированные `Stage1..7`, мёртвые поля. Главные **функциональные проблемы**: `CancellationToken` в `SyncDocuments` не подключён; `PushDto` не ловит исключения вне `try` и не возвращает `GrDtoPushFailed` на ошибки БД/валидации; `RequiredDocumentId` `Guid.Empty` не нормализуется; `DateCreatedUtc` не UTC-enforced; `StartOfTheDay` не конвертирует и дефолт `DateTimeKind.Local`; `ImportDocsForDate` не изолирует ошибки, `FindType(null)`, `PayloadTypeName!`, `PayloadJson!`, `FILENAME_PATTERN` `[A-Za-z]+` + `\d{18,}`, нет порядка + `RequiredDocumentNotExists` без retry; `NewtonsoftJsonSerializer` возвращает пустой `Activator.CreateInstance` / глушит; `DtoOf<T>` требует `IPayload` без `where`; `UserId == Guid.Empty` не ловит `null`; `Mutex` + `Task.Run` + `_docCache` not thread-safe; sync `PushDto`/`SyncDocuments` не сериализованы; `_getPasswordHashHandler` мёртв/unsalted SHA-256; `_payloadType_Id_Cache`; `SkipDocumentCreation`; `GrDtoPushFailed` `DtoPayloadTypeName`; `DodbContextBase` модель; EF Core 8 vs 9; NUnit order; README/XML-doc. Ничего не сломано «не компилируется» по чтению, но надёжность синхронизации и контракт `PushDto` требуют доработки. 

*Сгенерировано как аналитический отчёт; исходные файлы не изменялись.*
