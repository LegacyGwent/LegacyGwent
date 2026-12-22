"""Standalone read-only report for completed training observation samples."""

import json
import os
from pathlib import Path
import tempfile


def render(rows: list[dict], output: Path) -> None:
    """Publish an offline HTML snapshot atomically, including on Windows."""
    page = _document(rows)
    output = Path(output)
    output.parent.mkdir(parents=True, exist_ok=True)
    temporary = None
    try:
        with tempfile.NamedTemporaryFile(
            mode="w", encoding="utf-8", dir=output.parent,
            prefix=f".{output.name}.", suffix=".tmp", delete=False,
        ) as stream:
            temporary = Path(stream.name)
            stream.write(page)
        os.replace(temporary, output)
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


def _document(rows: list[dict]) -> str:
    data = json.dumps(sorted(rows, key=lambda row: row["step"]), ensure_ascii=True, allow_nan=False)
    # Embedded JSON is inert, even if a supplied timestamp contains HTML markup.
    return _PAGE.replace("__OBSERVATIONS__", data.replace("<", "\\u003c"))


_PAGE = r'''<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="UTF-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<meta http-equiv="refresh" content="30">
<title>Legacy Gwent · AI 训练观测</title>
<style>
:root {
    color-scheme: dark;
    --bg:#10151c; --panel:#171e28; --panel-up:#202a37; --border:#303d4c;
    --ink:#edf2f7; --muted:#99adc0; --accent:#87dccc;
    font: 15px/1.5 system-ui, "Microsoft YaHei", sans-serif;
    font-variant-numeric: tabular-nums;
}
* { box-sizing:border-box; }
body { margin:0; background:var(--bg); color:var(--ink); }
main { width:min(1480px, 100%); margin:auto; padding:32px clamp(16px,3.5vw,48px) 48px; }
header { display:flex; align-items:flex-start; justify-content:space-between; gap:16px; padding:0 0 24px; border-bottom:1px solid var(--border); flex-wrap:wrap; }
.brand { color:var(--accent); letter-spacing:.14em; font-size:12px; font-weight:700; text-transform:uppercase; }
h1 { font-size:clamp(26px,3vw,36px); margin:5px 0 4px; letter-spacing:.01em; line-height:1.2; }
.status { display:grid; gap:4px; color:var(--muted); text-align:right; font-size:13px; }
.status strong { color:var(--ink); font-size:14px; }
.status a { color:var(--accent); text-decoration:none; }
.dot { display:inline-block; vertical-align:1px; width:8px; height:8px; border-radius:50%; background:#87dccc; margin-right:7px; box-shadow:0 0 10px #87dccc44; }
.intro { color:var(--muted); margin:18px 0 22px; font-size:14px; }
.summary { display:grid; grid-template-columns:repeat(4,minmax(0,1fr)); gap:14px; margin-bottom:30px; }
.card, .panel { border:1px solid var(--border); border-radius:14px; background:var(--panel); box-shadow:0 5px 16px #080c121a; }
.card { padding:17px 19px; border-top:2px solid var(--series,var(--border)); }
.caption { color:var(--muted); font-size:13px; }
.value { font-size:clamp(27px,3vw,35px); font-weight:700; letter-spacing:-.03em; margin:8px 0 4px; color:var(--series,var(--ink)); white-space:nowrap; }
.detail { color:var(--muted); font-size:12px; }
h2 { font-size:21px; font-weight:650; margin:0 0 13px; }
.charts { display:grid; grid-template-columns:repeat(2,minmax(0,1fr)); gap:14px; }
.panel { min-width:0; padding:18px 20px 12px; }
.wide { grid-column:1/-1; }
.panel h3 { font-size:17px; margin:0 0 3px; }
.panel p { margin:0 0 10px; color:var(--muted); font-size:12px; }
.legend { display:flex; flex-wrap:wrap; gap:5px 17px; margin:10px 0 5px; font-size:12px; color:var(--muted); }
.key { display:flex; align-items:center; gap:6px; white-space:nowrap; }
.key::before { content:""; width:18px; height:3px; border-radius:3px; background:var(--line); }
.plot { position:relative; width:100%; }
.plot svg { display:block; width:100%; height:270px; touch-action:pan-y; overflow:visible; }
.wide .plot svg { height:320px; }
.tip { position:absolute; pointer-events:none; display:none; z-index:5; background:#101820ed; border:1px solid #4c6375; box-shadow:0 5px 15px #0005; padding:9px 12px; border-radius:9px; font-size:12px; min-width:150px; max-width:100%; }
.tip time { display:block; color:var(--muted); margin-bottom:5px; }
.tip-line { display:flex; justify-content:space-between; gap:12px; white-space:nowrap; }
.empty { color:var(--muted); padding:42px 12px; text-align:center; }
.table-panel { margin-top:30px; }
.table-wrap { overflow:auto; max-height:580px; border-radius:7px; border:1px solid var(--border); }
table { border-collapse:separate; border-spacing:0; white-space:nowrap; width:100%; text-align:right; font-size:12px; }
th,td { padding:9px 12px; border-bottom:1px solid #303d4c80; }
th { background:var(--panel-up); color:var(--muted); font-weight:650; position:sticky; top:0; z-index:2; }
td:first-child, th:first-child { text-align:left; position:sticky; left:0; background:var(--panel); }
th:first-child { z-index:3; background:var(--panel-up); }
tr:nth-child(even) { background:#1b2530; }
tr:nth-child(even) td:first-child { background:#1b2530; }
tr:hover, tr:hover td:first-child { background:#263644; }
.milestone { color:#f2ce8d; font-weight:650; }
footer { color:var(--muted); font-size:12px; margin-top:24px; }
@media(max-width:850px) { .summary { grid-template-columns:repeat(2,minmax(0,1fr)); } .charts { grid-template-columns:1fr; } }
@media(max-width:480px) { main { padding-top:20px; } .summary { gap:9px; } .card,.panel { padding:12px; } .status { text-align:left; } .value { font-size:26px; } .wide .plot svg { height:290px; } }
@media(prefers-reduced-motion:reduce) { * { scroll-behavior:auto; } }
</style>
</head>
<body>
<main>
<header>
    <div><div class="brand">Legacy Gwent / AI Training</div><h1>训练实时观测</h1></div>
    <div class="status"><strong><span class="dot"></span><span id="updated">等待观测样本</span></strong><div>页面每 30 秒刷新 · <a href="" onclick="location.reload();return false">立即刷新</a></div></div>
</header>
<p class="intro">每个点是一轮已完成的观测样本，胜率存在抽样波动。仅用于观察训练趋势，不作为选拔门禁。所有曲线的纵轴随观测范围调整，请以标注刻度为准。</p>
<section class="summary" id="summary" aria-label="最新观测概况"></section>
<h2>训练趋势</h2>
<section class="charts" id="charts" aria-label="按训练波次排列的趋势"></section>
<section class="panel table-panel">
    <h3>历次观测明细</h3><p>最新样本在前，横向滚动查看全部指标。— 表示缺少观测。</p>
    <div class="table-wrap" id="table" tabindex="0" aria-label="历次观测数据表"></div>
</section>
<footer>横轴为训练波次，悬停可查看观测时间和累计训练局数。触屏点击曲线区域可查看对应样本。</footer>
<noscript>请启用浏览器 JavaScript 以查看交互式图表与数据表。</noscript>
</main>
<script type="application/json" id="observations">__OBSERVATIONS__</script>
<script>
"use strict";
const rows = JSON.parse(document.getElementById('observations').textContent);
const colors = ['#87dccc','#8fb5ff','#f2ce8d','#fa9c99','#c2a9ee','#b9d98c'];
const fullNote = '420 局，v2 当轮精英自由竞价 0～12 点，v1 固定 1 点。';
const mirrorNote = '210 局，双方使用相同 v1 卡组、出价 1 点，交换先后手。两项均仅 v2 开启护栏。';
const arenaNote = '里程碑 300 局固定镜像擂台观测，只读且不参与选拔。';
const configurations = [
    {title:'胜率', note:fullNote + mirrorNote + arenaNote + ' 擂台虚线连接实测里程碑。', keys:['full_win','mirror_win','arena_win'], labels:['全装','同牌','擂台'], percent:true, baseline:50, wide:true},
    {title:'出价分布', note:'同一观测样本的最低、平均和最高 Bid 值。', keys:['bid_mean','bid_min','bid_max'], labels:['平均','最低','最高'], percent:false},
    {title:'出价边界与首局行为', note:'R1 分母仅含 v2 全装自然先手局，统计此前出牌数（含领袖）≤1 或为 0 的主动让过。赛点护栏启用率为每场至少一次启用赛点 Pass 屏蔽的局占比。', keys:['bid_boundary','r1_early','r1_zero','guard_rate'], labels:['出价触边','R1 先手≤1张过牌','R1 先手零张过牌','赛点护栏启用率'], percent:true},
    {title:'关键卡牌及效果观测', note:'每项为当轮精英池含对应组件的卡组比例。同一套牌可以含多类组件。', keys:['spy','removal','igni','muzzle','lock','nova'], labels:['间谍','去除','伊格尼','嘴套','锁定','新星'], percent:true, wide:true},
];

const valid = value => typeof value === 'number' && Number.isFinite(value);
const count = value => valid(value) ? value.toLocaleString('zh-CN') : '—';
const valueText = (value, percent) => valid(value) ? value.toLocaleString('zh-CN', {maximumFractionDigits:2}) + (percent ? '%' : '') : '—';
function element(tag, className, text) {
    const item = document.createElement(tag);
    if (className) item.className = className;
    if (text !== undefined) item.textContent = text;
    return item;
}
function summaryCard(label, value, detail, color) {
    const card = element('div', 'card');
    if (color) card.style.setProperty('--series', color);
    card.append(element('div','caption',label), element('div','value',value), element('div','detail',detail));
    document.querySelector('#summary').append(card);
}
const latest = rows.at(-1);
const lastArena = rows.findLast(row => valid(row.arena_win));
if (latest) document.querySelector('#updated').textContent = '最新样本 · ' + latest.time;
summaryCard('累计训练局数', count(latest?.games), latest ? '第 '+count(latest.step)+' 波 · 阶段 '+latest.stage+(latest.milestone?' · 里程碑':'') : '尚无已完成样本');
summaryCard('全装胜率', valueText(latest?.full_win,true), fullNote + (valid(latest?.first) ? ' v2 先手 '+latest.first+' 局，后手 '+(420-latest.first)+' 局。' : ''), colors[0]);
summaryCard('同牌胜率', valueText(latest?.mirror_win,true), mirrorNote, colors[1]);
summaryCard('最近擂台胜率', valueText(lastArena?.arena_win,true), lastArena ? '第 '+count(lastArena.step)+' 波 · '+arenaNote : arenaNote, colors[2]);

function svgNode(parent, name, attributes, text) {
    const node = document.createElementNS('http://www.w3.org/2000/svg', name);
    for (const [key,value] of Object.entries(attributes)) node.setAttribute(key, value);
    if (text !== undefined) node.textContent = text;
    parent.append(node);
    return node;
}

function axis(values, percent, baseline) {
    if (baseline !== undefined) values.push(baseline);
    const low = Math.min(...values), high = Math.max(...values);
    const spread = Math.max(high-low, percent ? 20 : 1);
    const padded = spread * 1.15;
    const rawStep = padded / 4;
    const order = 10 ** Math.floor(Math.log10(rawStep));
    const step = [1,2,2.5,5,10].map(n=>n*order).find(n=>n>=rawStep);
    const middle = (low + high)/2;
    let min = Math.floor((middle-padded/2)/step)*step;
    let max = Math.ceil((middle+padded/2)/step)*step;
    if (percent) { min = Math.max(0,min); max = Math.min(100,max); }
    const ticks = [];
    for (let t=min; t<=max+1e-8; t+=step) ticks.push(Number(t.toPrecision(10)));
    if (ticks.at(-1) < max-1e-8) ticks.push(max);
    return {min,max,ticks};
}

function chart(config) {
    const panel = element('article',config.wide?'panel wide':'panel');
    const legend=element('div','legend');
    config.labels.forEach((label,i)=>{
        const item=element('span','key',label);
        item.style.setProperty('--line',colors[i]);
        legend.append(item);
    });
    if (config.baseline !== undefined) {
        const baselineKey=element('span','key',config.baseline+'% 参考线');
        baselineKey.style.setProperty('--line','#75899b');
        legend.append(baselineKey);
    }
    const plot=element('div','plot');
    panel.append(element('h3','',config.title),element('p','',config.note),legend,plot);
    document.querySelector('#charts').append(panel);
    const values=rows.flatMap(row=>config.keys.map(key=>row[key])).filter(valid);
    if (!values.length) { plot.append(element('div','empty','等待观测样本')); return; }
    const bounds=axis(values,config.percent,config.baseline);

    function draw() {
        plot.replaceChildren();
        const width=plot.clientWidth, height=config.wide? (width<480?290:320) :270;
        const margin={left:58,right:16,top:12,bottom:41};
        const innerWidth=Math.max(1,width-margin.left-margin.right);
        const innerHeight=height-margin.top-margin.bottom;
        const first=rows[0].step,last=rows.at(-1).step;
        const x=row=>margin.left+innerWidth*(last===first ? 0.5 : (row.step-first)/(last-first));
        const y=value=>margin.top+innerHeight*(bounds.max-value)/(bounds.max-bounds.min);
        const svg=svgNode(plot,'svg',{viewBox:'0 0 '+width+' '+height,role:'img','aria-label':config.title+'趋势图'});
        svg.style.height=height+'px';
        for (const tick of bounds.ticks) {
            const isBaseline=tick===config.baseline;
            svgNode(svg,'line',{x1:margin.left,x2:width-margin.right,y1:y(tick),y2:y(tick),stroke:isBaseline?'#75899b':'#303d4c','stroke-dasharray':isBaseline?'4 5':'','stroke-width':1});
            svgNode(svg,'text',{x:margin.left-9,y:y(tick)+4,fill:'#99adc0','font-size':11,'text-anchor':'end'},valueText(tick,config.percent));
        }
        if (config.baseline!==undefined && !bounds.ticks.includes(config.baseline)) {
            svgNode(svg,'line',{x1:margin.left,x2:width-margin.right,y1:y(config.baseline),y2:y(config.baseline),stroke:'#75899b','stroke-dasharray':'4 5'});
        }
        const n=Math.min(last-first+1,Math.max(2,Math.floor(innerWidth/72)+1));
        for (let i=0;i<n;i++) {
            const row={step:Math.round(first+i*(last-first)/Math.max(1,n-1))};
            svgNode(svg,'text',{x:x(row),y:height-22,fill:'#99adc0','font-size':11,'text-anchor':'middle'},count(row.step));
        }
        svgNode(svg,'text',{x:(margin.left+width-margin.right)/2,y:height-4,fill:'#99adc0','font-size':11,'text-anchor':'middle'},'训练波次');
        const lines=[];
        config.keys.forEach((key,i)=>{
            const observations=rows.filter(row=>valid(row[key]));
            let penDown=false;
            const commands=[];
            for (const row of key==='arena_win' ? observations : rows) {
                if (!valid(row[key])) { penDown=false; continue; }
                commands.push((penDown?'L':'M')+' '+x(row)+' '+y(row[key]));
                penDown=true;
            }
            svgNode(svg,'path',{d:commands.join(' '),fill:'none',stroke:colors[i],'stroke-width':2.2,'stroke-linejoin':'round','stroke-linecap':'round','stroke-dasharray':key==='arena_win'?'5 5':''});
            observations.forEach(row=>{
                svgNode(svg,'circle',{cx:x(row),cy:y(row[key]),r:key==='arena_win'?4:observations.length<=60?2.6:1.7,fill:colors[i],stroke:'#171e28','stroke-width':1});
            });
            lines.push(svgNode(svg,'circle',{r:5,fill:colors[i],stroke:'#171e28','stroke-width':2,visibility:'hidden'}));
        });
        const guide=svgNode(svg,'line',{y1:margin.top,y2:height-margin.bottom,stroke:'#b9c5d5','stroke-dasharray':'4 4',visibility:'hidden'});
        const tip=element('div','tip');
        plot.append(tip);
        function show(event) {
            const rect=svg.getBoundingClientRect();
            const position=(event.clientX-rect.left)*width/rect.width;
            const row=rows.reduce((best,next)=>Math.abs(x(next)-position)<Math.abs(x(best)-position)?next:best);
            guide.setAttribute('x1',x(row)); guide.setAttribute('x2',x(row)); guide.setAttribute('visibility','visible');
            tip.replaceChildren(element('strong','', '第 '+count(row.step)+' 波 · '+count(row.games)+' 局'), element('time','',row.time+(row.milestone?' · 里程碑':'')));
            config.keys.forEach((key,i)=>{
                const metric=row[key];
                const line=element('div','tip-line');
                const label=element('span','',config.labels[i]); label.style.color=colors[i];
                line.append(label,element('strong','',valueText(metric,config.percent)));
                tip.append(line);
                lines[i].setAttribute('visibility',valid(metric)?'visible':'hidden');
                if (valid(metric)) { lines[i].setAttribute('cx',x(row)); lines[i].setAttribute('cy',y(metric)); }
            });
            tip.style.display='block';
            const left=x(row)+12+tip.offsetWidth>width?x(row)-12-tip.offsetWidth:x(row)+12;
            tip.style.left=Math.max(0,left)+'px'; tip.style.top='4px';
        }
        svg.addEventListener('pointermove',show);
        svg.addEventListener('pointerdown',show);
        svg.addEventListener('pointerleave',()=>{
            tip.style.display='none'; guide.setAttribute('visibility','hidden');
            lines.forEach(line=>line.setAttribute('visibility','hidden'));
        });
    }
    draw();
    new ResizeObserver(draw).observe(plot);
}
configurations.forEach(chart);

const columns = [
    ['step','波次'],['games','累计局数'],['time','观测时间'],['stage','阶段'],['milestone','里程碑'],['first','全装先手局数'],
    ...configurations.flatMap(config=>config.keys.map((key,i)=>[key,config.labels[i]+(config.percent?' (%)':''),config.percent])),
];
const table=element('table');
const head=element('thead'); const header=element('tr');
columns.forEach(([,label])=>{ const cell=element('th','',label); cell.scope='col'; header.append(cell); });
head.append(header); table.append(head);
const body=element('tbody');
for (const row of [...rows].reverse()) {
    const record=element('tr');
    for (const [key,,percent] of columns) {
        const value=row[key];
        const shown=key==='milestone'?(value?'是':'否'):key==='time'?(value||'—'):valueText(value,percent);
        record.append(element('td',key==='milestone'&&value?'milestone':'',shown));
    }
    body.append(record);
}
if (!rows.length) { const record=element('tr'); const cell=element('td','empty','等待观测样本'); cell.colSpan=columns.length; record.append(cell); body.append(record); }
table.append(body); document.querySelector('#table').append(table);
</script>
</body>
</html>
'''
