# Účetní export plateb a vratek

Administrační stránka `Admin → Exporty` nabízí samostatný CSV export
`Účetní ČSOB reconciliation`. Export je POST-only, používá antiforgery ochranu,
je omezený na 100 000 datových řádků a jeho vytvoření se zapisuje do auditu jako
`export.payment-reconciliation`.

Export obsahuje pouze identifikátory a finanční/provozní pole potřebná pro
párování s centrálním ČSOB výpisem. Neobsahuje jméno ani e-mail zákazníka.
Stejně jako ostatní exporty používá UTF-8 s BOM, středník, CSV escaping a ochranu
proti formula injection.

## Model řádků

Řazení je deterministické: platby podle času vytvoření a FUA Payment ID, vratky
podle času požadavku a SettlementReturn ID a provider attempt podle času vzniku
a ID.

- platba bez vratky má jeden payment-only řádek;
- vratka bez provider attemptu má jeden řádek vratky;
- každý provider attempt má vlastní řádek.

Model proto neztrácí opakované partial refundy ani historii Reverse → Refund.
Pole zahrnují `orderNo`, `payId`, FUA Payment ID, finanční časy, částku a měnu,
účel, číslo zakázky a pracoviště, finanční dokument a kompletní identitu/stav/časy
vratky a provider attemptu včetně stabilního `Provider-attempt ID`.

## Měsíční účetní XLSX a hlášení tržeb

Záložka **Hlášení tržeb** je osmým listem účetního exportu pro bezhotovostní
operace FUA Pay. Tisková podoba vyžaduje celý uzavřený měsíc podle
Europe/Prague, doložené rozúčtování, jednoznačné mapování a schválenou šablonu.
Při chybě zůstává k dispozici diagnostický sešit a seznam důvodů na listu
**Kontroly**.

Rozúčtování přehrává kredit podle ID účtu a posloupnosti. Doložený převod
SafeQ rozšiřuje historický kredit. Úhrada služby nejdřív čerpá historický
kredit a vratka zakázky placené kreditem obnovuje prokázaný původní poměr.
Vratka karetního dobití čerpá z ostatního kreditu. Ruční dobití, korekce,
chybějící posloupnost nebo nedoložený původ blokují úplné rozúčtování
dotčeného výkazu. Kanonické finanční součty mají vlastní kontroly.
Hlášení vychází z hrubých částek a měsíční změny ostatního kreditu.
Dříve přidělené částky a bankovní vypořádání vyžadují externí potvrzení.

### Soukromé podklady pro tisk

- `AccountingWorkbook:ClassroomPrintSourceId` určuje ověřený zdroj tisku.
  `AccountingWorkbook:ClassroomServiceUnitId` váže jeho debit na účtující
  pracoviště podle stabilního ID. Hrubá hodnota a krytí učebny zůstávají dohledatelné.
- `AccountingWorkbook:Statement:Centres` mapuje klíče `G24`, `G25`, `G26`,
  `G27` na čtyři různá ID pracovišť. Klíče odpovídají původní šabloně
  a ve výsledku se vykreslí do `G13:G16`. Rozdíl konečného a počátečního
  ostatního kreditu je v `G17`. Všechny službové události musí mít pracoviště
  v tomto mapování.
- `AccountingWorkbook:Statement:TemplatePath` a `TemplateSha256` určují
  místní chráněnou kopii schváleného souboru XLSX a SHA-256 této kopie.
  V jednorázově připravené kopii nahraďte měsíc v `B22` textem
  `{month}` a datum v `E9` textem `{date}`. Ponechte statické části
  těchto textů a formátování buněk. Vymažte hodnoty `G24:G28` a uložený
  výsledek vzorce `SUM(G24:G28)` v `G29`. Výkaz uvede datum zachycení
  snapshotu podle Europe/Prague.
- Aplikace na kopii zachová šířky sloupců, výšky ponechaných řádků,
  sloučení, vektorovou grafiku a tiskové nastavení A4 na výšku.
  Odstraní celé původní řádky 11 až 21 a výsledný součet umístí do `G18`.

### Ověření na izolované databázi

Použijte novou jednorázovou PostgreSQL 16 pouze se syntetickými daty.
Ověřte loopback adresu, port, databázi `fuapay_test_f4_…` a vyhrazeného
uživatele. SQL stávajících migrací aplikujte samostatně stejným postupem
jako v repozitářovém CI. Použijte čisté testovací prostředí bez provozních
proměnných a bez bankovních údajů. Nastavte
`Database__ApplyMigrationsOnStart=false`, `DevelopmentData__Enabled=false`,
`DevelopmentData__ResetOnStart=false`, `StagingTestMode__Enabled=false`,
`Payments__Provider=Development`, `Csob__Enabled=false`, `Entra__Enabled=false`,
`PrintPayments__Enabled=false` a `PrintCredentials__Enabled=false`.
Vývojový poskytovatel umožňuje syntetické scénáře úplné regresní sady.
Nastavte `FUA_PAY_DATABASE_TESTS_ALLOWED=1`
a explicitní `ConnectionStrings__FuaPay` s `Pooling=false`. Spusťte
`dotnet test tests/FuaPay.DatabaseTests/FuaPay.DatabaseTests.csproj -c Release --no-build --no-restore`.
Úplná sada zahrnuje kontrolu snímku, jednoho auditního zápisu, původních
exportů, přenosu historického SafeQ kreditu přes hranici měsíce i stažení
hotového osmého listu.
