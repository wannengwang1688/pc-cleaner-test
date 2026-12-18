import re, uuid, datetime, urllib.request, html, sys, hashlib, base64, os
BASE="https://fe3.delivery.mp.microsoft.com/ClientWebService/client.asmx"
def fmt(dt): return dt.strftime("%Y-%m-%dT%H:%M:%S.000Z")
def envelope(action,to,ticket,body):
    now=datetime.datetime.now(datetime.timezone.utc)
    return f'''<s:Envelope xmlns:a="http://www.w3.org/2005/08/addressing" xmlns:s="http://www.w3.org/2003/05/soap-envelope"><s:Header><a:Action s:mustUnderstand="1">http://www.microsoft.com/SoftwareDistribution/Server/ClientWebService/{action}</a:Action><a:MessageID>urn:uuid:{uuid.uuid4()}</a:MessageID><a:To s:mustUnderstand="1">{to}</a:To><o:Security s:mustUnderstand="1" xmlns:o="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd"><Timestamp xmlns="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd"><Created>{fmt(now)}</Created><Expires>{fmt(now+datetime.timedelta(minutes=30))}</Expires></Timestamp><wuws:WindowsUpdateTicketsToken wsu:id="ClientMSA" xmlns:wsu="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd" xmlns:wuws="http://schemas.microsoft.com/msus/2014/10/WindowsUpdateAuthorization"><TicketType Name="MSA" Version="1.0" Policy="MBI_SSL">{ticket}</TicketType></wuws:WindowsUpdateTicketsToken></o:Security></s:Header><s:Body><{action} xmlns="http://www.microsoft.com/SoftwareDistribution/Server/ClientWebService">{body}</{action}></s:Body></s:Envelope>'''
def post(url,action,ticket,body):
    req=urllib.request.Request(url,data=envelope(action,url,ticket,body).encode(),headers={"Content-Type":"application/soap+xml; charset=utf-8","Accept":"application/soap+xml","User-Agent":"Windows-Update-Agent/10.0.10011.16384 Client-Protocol/1.40"})
    with urllib.request.urlopen(req,timeout=120) as r: return r.read().decode('utf-8','replace')
NONLEAF=[1,2,3,11,19,544,549,2359974,2359977,5169044,8788830,23110993,23110994,54341900,54343656,59830006,59830007,59830008,60484010,62450018,62450019,62450020,66027979,66053150,97657898,98822896,98959022,98959023,98959024,98959025,98959026,104433538,104900364,105489019,117765322,129905029,130040031,132387090,132393049,133399034,138537048,140377312,143747671,158941041,158941042,158941043,158941044,159123858,159130928,164836897,164847386,164848327,164852241,164852246,164852252,164852253]
# cached list loaded from embedded file if present else nonleaf
CACHED=NONLEAF
try:
    import fe3_ids; CACHED=fe3_ids.CACHED
except Exception: pass
lang="zh-CN"
ATTRS=("BranchReadinessLevel=CB;CurrentBranch=rs_prerelease;OEMModel=Virtual Machine;FlightRing=WIS;AttrDataVer=21;SystemManufacturer=Microsoft Corporation;"
 f"InstallLanguage={lang};OSUILocale={lang};InstallationType=Client;FlightingBranchName=external;FirmwareVersion=Hyper-V UEFI Release v2.5;"
 "SystemProductName=Virtual Machine;OSSkuId=48;FlightContent=Branch;App=WU;OEMName_Uncleaned=Microsoft Corporation;"
 "AppVer=10.0.16184.1001;OSArchitecture=AMD64;SystemSKU=None;UpdateManagementGroup=2;IsFlightingEnabled=1;IsDeviceRetailDemo=0;"
 "TelemetryLevel=3;OSVersion=10.0.16184.1001;DeviceFamily=Windows.Desktop;")
def intlist(n,v): return f"<{n}>"+"".join(f"<int>{x}</int>" for x in v)+f"</{n}>"
cat=sys.argv[1]; needle=sys.argv[2]; outdir=sys.argv[3]
now=datetime.datetime.now(datetime.timezone.utc)
resp=post(BASE,"GetCookie","<User />",f"<oldCookie></oldCookie><lastChange>{fmt(now-datetime.timedelta(days=730))}</lastChange><currentTime>{fmt(now)}</currentTime><protocolVersion>1.40</protocolVersion>")
cookie=re.search(r'<EncryptedData>(.*?)</EncryptedData>',resp,re.S).group(1)
body=f'''<cookie><Expiration>2045-03-11T02:02:48Z</Expiration><EncryptedData>{html.escape(cookie)}</EncryptedData></cookie><parameters><ExpressQuery>false</ExpressQuery>{intlist("InstalledNonLeafUpdateIDs",NONLEAF)}{intlist("OtherCachedUpdateIDs",CACHED)}<SkipSoftwareSync>false</SkipSoftwareSync><NeedTwoGroupOutOfScopeUpdates>true</NeedTwoGroupOutOfScopeUpdates><FilterAppCategoryIds><CategoryIdentifier><Id>{cat}</Id></CategoryIdentifier></FilterAppCategoryIds><TreatAppCategoryIdsAsInstalled>true</TreatAppCategoryIdsAsInstalled><AlsoPerformRegularSync>false</AlsoPerformRegularSync><ComputerSpec/><ExtendedUpdateInfoParameters><XmlUpdateFragmentTypes><XmlUpdateFragmentType>Extended</XmlUpdateFragmentType></XmlUpdateFragmentTypes><Locales><string>{lang}</string><string>zh</string></Locales></ExtendedUpdateInfoParameters><ClientPreferredLanguages><string>{lang}</string><string>zh</string></ClientPreferredLanguages><ProductsParameters><SyncCurrentVersionOnly>false</SyncCurrentVersionOnly><DeviceAttributes>{html.escape(ATTRS)}</DeviceAttributes><CallerAttributes>Interactive=1;IsSeeker=0;</CallerAttributes><Products/></ProductsParameters></parameters>'''
resp=post(BASE,"SyncUpdates","Retail",body)
open("sync.xml","w",encoding="utf-8").write(resp); resp=html.unescape(resp)
print("sync len",len(resp))
# map numeric ID -> identity
ident={}
for m in re.finditer(r'<UpdateInfo><ID>(\d+)</ID>(.*?)</UpdateInfo>',resp,re.S):
    im=re.search(r'UpdateIdentity UpdateID="([^"]+)" RevisionNumber="(\d+)"',m.group(2))
    if im: ident[m.group(1)]=(im.group(1),im.group(2))
print("identities",len(ident))
# files
cands=[]
for m in re.finditer(r'<ID>(\d+)</ID>\s*<Xml>(.*?)</Xml>',resp,re.S):
    for fm in re.finditer(r'<File ([^>]+?)(?:/>|>(.*?)</File>)',m.group(2),re.S):
        attrs=fm.group(1)
        def a(k):
            mm=re.search(k+r'="([^"]*)"',attrs); return mm.group(1) if mm else ""
        isi=a("InstallerSpecificIdentifier")
        if needle.lower() in isi.lower():
            cands.append((m.group(1),a("FileName"),a("Size"),a("Digest"),isi))
print("cands",cands)
if not cands: sys.exit("no candidate")
# pick largest
cands.sort(key=lambda c:int(c[2] or 0),reverse=True)
nid,fn,size,digest,isi=cands[0]
uid,rev=ident[nid]
print("chosen",isi,size,uid,rev)
body2=f"<updateIDs><UpdateIdentity><UpdateID>{uid}</UpdateID><RevisionNumber>{rev}</RevisionNumber></UpdateIdentity></updateIDs><infoTypes><XmlUpdateFragmentType>FileUrl</XmlUpdateFragmentType><XmlUpdateFragmentType>FileDecryption</XmlUpdateFragmentType></infoTypes><deviceAttributes>{html.escape(ATTRS)}</deviceAttributes>"
resp2=post(BASE+"/secured","GetExtendedUpdateInfo2","Retail",body2)
open("ext.xml","w",encoding="utf-8").write(resp2)
resp2u=html.unescape(resp2)
pairs=re.findall(r'<FileDigest>([^<]+)</FileDigest><Url>(https?://[^<]+)</Url>',resp2u)
print("pairs",[(d,u[:60]) for d,u in pairs])
url=[u for d,u in pairs if d==digest][0]
print(url[:120])
os.makedirs(outdir,exist_ok=True)
out=os.path.join(outdir,isi+".AppxBundle")
req=urllib.request.Request(url,headers={"User-Agent":"Microsoft-Delivery-Optimization/10.0"})
data=urllib.request.urlopen(req,timeout=300).read()
open(out,"wb").write(data)
print(out,len(data),hashlib.sha256(data).hexdigest())
# verify digest (sha1 b64 usually)
raw=base64.b64decode(digest)
calc=hashlib.sha1(data).digest() if len(raw)==20 else hashlib.sha256(data).digest()
print("digest ok",calc==raw)
if calc!=raw: sys.exit("digest mismatch")
