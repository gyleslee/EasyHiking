param(
    [Parameter(Mandatory)][string]$Assets,
    [Parameter(Mandatory)][string]$Output
)

$ErrorActionPreference = 'Stop'
$Assets = (Resolve-Path -LiteralPath $Assets).Path
$Output = [IO.Path]::GetFullPath($Output)
$mappingPath = Join-Path $PSScriptRoot '../src/HikingGuide.Infrastructure/Maps/Themes/LocusMapTagMapping.xml'
[xml]$mapping = [IO.File]::ReadAllText($mappingPath)
[xml]$preset = [IO.File]::ReadAllText((Join-Path $Assets 'preset.xml'))
[xml]$style = [IO.File]::ReadAllText((Join-Path $Assets 'styles/Color-round.xml'))
$translations = @{}
foreach ($file in 'preset_zh-rCN.po', 'preset_zh.po') {
    $po = [IO.File]::ReadAllText((Join-Path $Assets $file))
    foreach ($match in [regex]::Matches($po, '(?m)^msgid "((?:[^"\\]|\\.)*)"\r?\nmsgstr "((?:[^"\\]|\\.)*)"')) {
        $key = $match.Groups[1].Value
        $name = $match.Groups[2].Value
        if ($name -match '[\u3400-\u9fff]' -and -not $translations.ContainsKey($key)) {
            $translations[$key] = ('"' + $name + '"' | ConvertFrom-Json)
        }
    }
}
$groups = @{
    'Highways'='道路与通行'; 'Water'='水系与航运'; 'Transport'='交通运输'
    'Facilities'='公共设施与服务'; 'Sports'='体育与户外'; 'Buildings'='建筑'
    'Land use and nature'='土地利用与自然'; 'Geography'='地理与地形'; 'Relations'='路线与区域'
    'Man Made'='人工构筑物'; 'Historic Places & Objects'='历史遗迹'; 'Shops'='商店'
    'Money'='金融服务'; 'Crafts'='手工业'; 'Offices'='办公机构'; 'Lifecycle'='废弃与停用'
    'Indoor elements'='室内设施'; 'Streets'='机动车道路'; 'Ways'='小径与慢行'
    'Waypoints'='道路附属设施'; 'Barriers'='障碍物'; 'Passageways'='通道'
    'Accommodation'='住宿与露营'; 'Food+Drinks'='餐饮'; 'Tourism'='旅游与导览'
    'Emergency'='应急救援'; 'Health'='医疗卫生'; 'Public Transport'='公共交通'
    'Public Transport (Legacy)'='公共交通'; 'Railway'='铁路'; 'Aerialway'='索道'
    'Car'='机动车设施'; 'Bicycle'='自行车设施'; 'Airport'='航空设施'; 'Shipping'='航运设施'
    'Leisure'='休闲设施'; 'Culture'='文化设施'; 'Education'='教育设施'
    'Sport Facilities'='运动场所'; 'Public Building'='公共建筑'; 'Place of Worship'='宗教场所'
    'Natural'='自然地物'; 'Land use'='土地利用'; 'Boundaries'='边界'; 'Routes'='路线'
}
$osmNames = @{
    'tourism=camp_site'='营地'; 'tourism=caravan_site'='房车营地'; 'tourism=viewpoint'='观景点'
    'tourism=alpine_hut'='山间小屋'; 'tourism=wilderness_hut'='野外避难屋'; 'tourism=information'='旅游信息'
    'tourism=picnic_site'='野餐地'; 'amenity=parking'='停车场'; 'amenity=parking_space'='停车位'
    'amenity=shelter'='遮蔽所'; 'amenity=drinking_water'='饮用水'; 'amenity=toilets'='公共厕所'
    'amenity=bench'='长椅'; 'amenity=restaurant'='餐馆'; 'amenity=cafe'='咖啡馆'
    'highway=path'='徒步小径'; 'highway=footway'='人行道'; 'highway=track'='田间道路'
    'highway=steps'='台阶'; 'highway=cycleway'='自行车道'; 'highway=via_ferrata'='铁索攀登线路'
    'highway=bus_stop'='公交站'; 'natural=peak'='山峰'; 'natural=saddle'='垭口'; 'natural=spring'='泉水'
    'natural=wood'='林地'; 'natural=scrub'='灌丛'; 'landuse=forest'='森林'; 'landuse=meadow'='草甸'
    'water=lake'='湖泊'; 'water=reservoir'='水库'; 'water=pond'='池塘'; 'waterway=stream'='溪流'
    'route=hiking'='徒步路线'; 'route=foot'='步行路线'; 'route=bicycle'='自行车路线'
    'emergency=phone'='紧急电话'; 'emergency=defibrillator'='自动体外除颤器'
}
function Translate-Group([string]$name, [string]$fallback) {
    if ($groups.ContainsKey($name)) { return $groups[$name] }
    if ($translations.ContainsKey($name)) { return $translations[$name] }
    return $fallback
}
$point = @{}; $way = @{}
foreach ($section in $mapping.DocumentElement.ChildNodes) {
    if ($section.LocalName -notin 'pois','ways') { continue }
    $index = if ($section.LocalName -eq 'pois') { $point } else { $way }
    foreach ($tag in $section.SelectNodes('./*[local-name()="osm-tag"]')) {
        if ($tag.GetAttribute('enabled') -eq 'false' -or $tag.GetAttribute('renderable') -eq 'false') { continue }
        $key = $tag.GetAttribute('key')
        foreach ($value in @($tag.GetAttribute('value')) + ($tag.GetAttribute('equivalent-values') -split ',')) {
            if ($value) { $index["$key=$value"] = $true }
        }
    }
}
function Has-Tag($index, $key, $value) {
    return $index.ContainsKey("$key=$value") -or $index.ContainsKey("$key=*")
}
function Get-WaySource($key, $value, $area) {
    if ($key -eq 'route') { return 'routes' }
    if ($key -eq 'boundary') { return 'boundaries' }
    if ($area) {
        if ($key -in 'building','building:part') { return 'buildings' }
        if ($key -eq 'water' -or ($key -eq 'natural' -and $value -in 'water','bay') -or
            ($key -eq 'waterway' -and $value -eq 'riverbank') -or ($key -eq 'landuse' -and $value -in 'reservoir','basin')) { return 'water' }
        if ($key -in 'landcover','natural' -or ($key -eq 'landuse' -and $value -in 'forest','grass','meadow')) { return 'landcover' }
        if ($key -in 'landuse','leisure','aeroway','aerialway','amenity','barrier','emergency','historic','man_made','military','office','power','shop','sport','tourism') { return 'landuse' }
    } else {
        if ($key -in 'highway','railway','tracknet') { return 'roads' }
        if ($key -eq 'waterway') { return 'waterways' }
        if ($key -in 'natural','aeroway','aerialway','amenity','barrier','emergency','historic','man_made','military','office','power','shop','sport','tourism') { return 'map_lines' }
    }
}
$features = [Collections.Generic.List[object]]::new()
$icons = [Collections.Generic.List[object]]::new()
$paths = @{}
$seen = @{}
foreach ($item in $preset.SelectNodes('//*[local-name()="item"]')) {
    $name = $item.GetAttribute('name')
    $parents = @($item.SelectNodes('ancestor::*[local-name()="group"]'))
    if ($parents.Count -eq 0) { continue }
    $group = Translate-Group $parents[0].GetAttribute('name') '其他地物'
    $category = if ($parents.Count -gt 1) { Translate-Group $parents[-1].GetAttribute('name') '' } else { '' }
    $types = $item.GetAttribute('type') -split ','
    $iconPath = $item.GetAttribute('icon')
    $iconFile = if ($iconPath -match '^icons/png/[\w .+()#-]+\.png$') { Join-Path $Assets ('images/' + $iconPath) }
    foreach ($tag in $item.SelectNodes('./*[local-name()="key"]')) {
        $key=$tag.GetAttribute('key')
        $value=$tag.GetAttribute('value')
        if ($key -notmatch '^[a-z_][a-z_0-9:]*$' -or $value -notmatch '^[a-z_0-9][a-z_0-9:.-]*$') { continue }
        $translated = $osmNames["$key=$value"] ?? $translations[$name]
        $sources = @(
            if ('node' -in $types -and (Has-Tag $point $key $value)) {
                if ($key -eq 'place') { 'places' } else { 'pois' }
            }
            if (Has-Tag $way $key $value) {
                if ('way' -in $types -or $key -in 'route','boundary') { Get-WaySource $key $value $false }
                if ('closedway' -in $types -or 'multipolygon' -in $types) { Get-WaySource $key $value $true }
            }
        )
        if ($sources.Count -eq 0) { continue }
        foreach ($source in $sources) {
            $id = "${source}:${key}:${value}"
            if (-not $translated -or $seen.ContainsKey($id)) { continue }
            $geometry = if ($source -in 'places','pois') {'点'} elseif ($source -in 'roads','waterways','boundaries','routes','map_lines') {'线'} else {'面'}
            $features.Add(@{Source=$source;Key=$key;Value=$value;Name=$translated;Group=$group;Category=$category;Geometry=$geometry})
            $seen[$id]=$true
        }
        if ($iconFile -and (Test-Path -LiteralPath $iconFile -PathType Leaf)) {
            $entry = 'icons/' + [IO.Path]::GetFileName($iconFile)
            $paths[$entry] = $iconFile
            $icons.Add(@{Path=$entry;Tag="$key=$value";Name=$translated})
        }
    }
}
$styles = [Collections.Generic.List[object]]::new()
foreach ($entry in $style.SelectNodes('//*[local-name()="feature"][@tags][@color]')) {
    $tag = $entry.GetAttribute('tags')
    $argb = $entry.GetAttribute('color')
    if ($tag -notmatch '^[a-z_:]+=[a-z_0-9]+$' -or $argb -notmatch '^[a-fA-F0-9]{8}$') { continue }
    $parts = $tag -split '=',2
    $source = Get-WaySource $parts[0] $parts[1] ($entry.GetAttribute('style') -eq 'FILL')
    if ($entry.GetAttribute('type') -ne 'way' -or -not $source) { continue }
    $dash = @($entry.SelectNodes('./dash/interval') | ForEach-Object { $_.GetAttribute('length') }) -join ','
    $threshold = $entry.GetAttribute('minVisibleZoom')
    $width = $entry.GetAttribute('widthFactor')
    $styles.Add(@{Source=$source;Tag=$tag;Color='#'+$argb.Substring(2);Opacity=[int][math]::Round([Convert]::ToInt32($argb.Substring(0,2),16)*100/255);Width=$width;Dash=$dash;Min=$threshold})
}

$notice = "Source: the local Vespucci-GL project, derived from Vespucci and the JOSM tagging preset.`n"
$notice += "https://github.com/MarcusWolschon/osmeditor4android`n"
$notice += "Preset labels and icons are kept in a separate local reference archive. See the original notices in this archive.`n"
[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Output)) | Out-Null
$temp = $Output + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
try {
    $archive = [IO.Compression.ZipFile]::Open($temp,[IO.Compression.ZipArchiveMode]::Create)
    try {
        $writer = [IO.StreamWriter]::new($archive.CreateEntry('reference.json').Open(),[Text.UTF8Encoding]::new($false))
        try { $writer.Write((@{Features=$features;Icons=$icons;Styles=$styles} | ConvertTo-Json -Depth 7 -Compress)) } finally { $writer.Dispose() }
        $writer = [IO.StreamWriter]::new($archive.CreateEntry('SOURCE.txt').Open())
        try { $writer.Write($notice) } finally { $writer.Dispose() }
        foreach ($file in 'LICENSE.txt','LICENSE-Apache.txt','LICENSE-GPL3.txt','josm-contributors.txt') {
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive,(Join-Path $Assets $file),$file) | Out-Null
        }
        foreach ($path in $paths.Keys) { [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive,$paths[$path],$path) | Out-Null }
    } finally { $archive.Dispose() }
    [IO.File]::Move($temp,$Output,$true)
} finally { [IO.File]::Delete($temp) }
"$($features.Count) features, $($paths.Count) icon files, $($styles.Count) styles"
