import fs from 'node:fs'
import path from 'node:path'
import {spawnSync} from 'node:child_process'
const suite={
graph:['connect(n,ops)','Офлайн динамическая связность неориентированного мультиграфа. Изначально n изолированных вершин 0..n-1. Операции массивы [op,u,v]. + добавляет копию ребра, - убирает одну копию (нет ребра — игнорировать), ? проверяет связность. Верни массив boolean по всем запросам. Петли допустимы. Не меняй вход. До 100000 операций, требуются интервалы активности с деревом отрезков и откатным DSU либо эквивалент по эффективности, обход графа на каждом запросе не подходит.',
"const run=(ops,n=5)=>f(n,ops)",
"eq(run([['+',1,2],['?',1,2],['-',1,2],['?',1,2]]),[true,false])",
"eq(run([['-',0,1],['+',0,1],['+',1,0],['-',0,1],['?',0,1],['-',1,0],['?',0,1]]),[true,false])",
"eq(run([['+',1,1],['?',1,1],['?',0,1],['-',1,1],['?',1,1]]),[true,false,true])",
"eq(run([]),[]);eq(run(Object.freeze([Object.freeze(['?',0,4])])),[false])",
`let seed=7823,r=n=>(seed=seed*16807%2147483647)%n,ops=[],ans=[],m=Array.from({length:22},()=>Array(22).fill(0));for(let i=0;i<3000;i++){let u=r(22),v=r(22),op='++---???'[r(8)];ops.push([op,u,v]);if(op==='?'){let s=new Set([u]);for(const x of s)m[x].forEach((w,y)=>{if(w)s.add(y)});ans.push(s.has(v))}else m[u][v]=m[v][u]=Math.max(0,m[u][v]+(op==='+'?1:-1))}eq(run(ops,22),ans)`,
`let n=30001,ops=[],ans=[];for(let i=1;i<n;i++)ops.push(['+',i-1,i]);for(let i=0;i<15000;i++){ops.push(['?',0,n-1],['-',i,i+1],['?',0,n-1],['+',i+1,i]);ans.push(true,false)}eq(run(ops,n),ans)`],
mesh:['sleeve(n,k,twist)','Построй индексированную 3D модель полой скрученной втулки с волнистой поверхностью. Верни {vertices,faces} из массивов троек чисел и троек индексов с нуля. Для каждого слоя j=0..k, t=j/k, z=4t добавь сначала внешнее кольцо n вершин, затем внутреннее n. Вершина i=0..n-1 имеет угол a=2πi/n+twist*t, радиус снаружи 2+0.2*cos(3*a)*sin(π*t), внутри 1. Координаты x=r*cos(a), y=r*sin(a). Соедини соответствующие вершины соседних слоёв треугольниками, замкни шов, торцы закрой кольцами без перекрытия отверстия. Ориентация наружу от материала, каждая грань невырожденная, каждое ребро дважды в противоположных направлениях. Без дублей вершин. Целые n>=6, k>=1, конечный twist с abs(twist)<=k*π/n, иначе RangeError.',
`const mesh=(n=12,k=4,w=0.6)=>f(n,k,w), sub=(a,b)=>a.map((v,i)=>v-b[i]),cross=([a,b,c],[x,y,z])=>[b*z-c*y,c*x-a*z,a*y-b*x],dot=(a,b)=>a.reduce((s,v,i)=>s+v*b[i],0)`,
"let m=mesh();eq(m.vertices.length,120);eq(m.faces.length,240)",
`for(let [n,k,w] of [[6,1,0],[17,9,-1],[24,12,1.3]]){let {vertices:v,faces:h}=mesh(n,k,w);eq(v.length,2*n*(k+1));eq(h.length,4*n*(k+1));v.forEach((p,i)=>{let t=Math.floor(i/(2*n))/k,a=2*Math.PI*(i%n)/n+w*t,r=i%(2*n)<n?2+.2*Math.cos(3*a)*Math.sin(Math.PI*t):1;eq(p.length,3);for(let x of sub(p,[r*Math.cos(a),r*Math.sin(a),4*t]))aCheck(x)});function aCheck(x){a.ok(Math.abs(x)<1e-8)}}`,
`let {vertices:v,faces:h}=mesh(19,5,-.4),s=new Set;for(let f of h){eq(f.length,3);for(let i=0;i<3;i++){let x=f[i],y=f[(i+1)%3];a.ok(Number.isInteger(x)&&v[x]&&x!==y);a.ok(!s.has(x+','+y));s.add(x+','+y)}}for(let e of s)a.ok(s.has(e.split(',').reverse().join(',')));eq(v.length-s.size/2+h.length,0)`,
`let {vertices:v,faces:h}=mesh(24,7,0.5);for(let f of h){let [p,q,r]=f.map(i=>v[i]),N=cross(sub(q,p),sub(r,p)),z=f.map(i=>v[i][2]);if(Math.max(...z)===Math.min(...z)){a.ok(z[0]===0||z[0]===4);a.ok(N[2]*(z[0]-2)>0)}else{let outer=f.map(i=>i%48<24);eq(new Set(outer).size,1);a.ok(dot(N,[p[0],p[1],0])*(outer[0]?1:-1)>0)}}`,
`for(let args of [[5,2,0],[6,0,0],[7,2.1,0],[12,1,1],[9,4,NaN],[10,4,Infinity]])a.throws(()=>f(...args),RangeError)`,
`let m=mesh(128,80,.3),vol=0;for(let [i,j,k] of m.faces)vol+=dot(m.vertices[i],cross(m.vertices[j],m.vertices[k]))/6;a.ok(Math.abs(vol-12.04*Math.PI)<.04)`],
codec:['decoder(limit)','Реализуй потоковый декодер сообщений. Возвращает {push(bytes),finish()}. push принимает Uint8Array произвольной длины, возвращает массив всех завершённых в этом вызове строк. Формат кадра: длина данных в байтах как канонический беззнаковый 32-битный LEB128, затем строго валидный UTF-8. Сохраняй BOM как символ, пустые строки допустимы. Кадры и заголовки могут быть разбиты по любым границам, не храни ссылки на вход. Длина выше limit, избыточный или переполненный заголовок, неверный UTF-8 — немедленно при выявлении, для UTF-8 при завершении кадра, брось Error("INVALID"). finish() возвращает undefined на границе кадра, иначе Error("INVALID"). После любой ошибки или finish любой вызов бросает Error("CLOSED"). Линейное время при побайтовой подаче, без выделения всего заявленного размера заранее. limit целое 0..4294967295.',
`const buf=(...x)=>Uint8Array.of(...x),bad=(fn,msg='INVALID')=>a.throws(fn,{message:msg})`,
"let d=f(10);eq(d.push(buf(2,65)),[]);eq(d.push(buf(66,0)),['AB','']);eq(d.finish(),undefined)",
`let d=f(500),b=Buffer.from('💎'.repeat(50));eq(d.push(buf(200)),[]);eq(d.push(buf(1,...b.slice(0,20))),[]);eq(d.push(buf(...b.slice(20),3,239,187,191)),['💎'.repeat(50),'﻿'])`,
`for(let b of [[128,0],[129,0],[255,255,255,255,16],[128,128,128,128,128],[2,192,128],[3,237,160,128],[1,240]]){let d=f(4294967295);bad(()=>d.push(buf(...b)));bad(()=>d.finish(),'CLOSED')}`,
`let d=f(3);bad(()=>d.push(buf(4)));bad(()=>d.push(buf()),'CLOSED');let x=f(0);eq(x.push(buf(0,0)),['','']);x.finish();bad(()=>x.finish(),'CLOSED')`,
`let d=f(6),b=buf(3,97);d.push(b);b.fill(0);eq(d.push(buf(98,99)),['abc']);for(let v of [[2,65],[128],[255,255,255,255,15]]){let x=f(4294967295);eq(x.push(buf(...v)),[]);bad(()=>x.finish())}`,
`let d=f(100000);d.push(buf(160,141,6));let b=buf(97);for(let i=0;i<99999;i++)eq(d.push(b),[]);eq(d.push(b),['a'.repeat(100000)])`],
route:['route(n,edges,s,t,k)','Ориентированный граф 0..n-1, edges массив [u,v,cost], целая стоимость 0..10000, возможны петли и параллельные дуги. Найди путь из s в t используя не более k купонов, каждый даёт floor(cost/2) за одну дугу, не более одного на дугу. Верни null если пути нет, иначе {cost,path}, path массив номеров вершин с концами. Минимизируй сначала цену, затем число дуг, затем лексикографически по ЧИСЛАМ весь путь. Не мутируй вход. n до 20000, дуг до 50000, 0<=k<=5. Не храни полные пути для каждой вершины, нужны линейная по размеру слоистого графа память и эффективная очередь приоритетов.',
"const e=(u,v,c=1)=>[u,v,c]",
"eq(f(3,[e(0,1,7),e(1,2,2),e(0,2,12)],0,2,1),{cost:5,path:[0,1,2]})",
"eq(f(3,[e(0,1)],0,2,2),null);eq(f(2,[e(0,0,0)],0,0,3),{cost:0,path:[0]})",
"eq(f(12,[e(0,10),e(10,1),e(1,11),e(0,2),e(2,9),e(9,11)],0,11,0),{cost:3,path:[0,2,9,11]})",
"eq(f(3,[e(0,1,0),e(1,0,0),e(1,2,0),e(0,2,1)],0,2,1),{cost:0,path:[0,2]})",
`let z=182,r=n=>(z=z*16807%2147483647)%n;for(let i=0;i<150;i++){let E=Array.from({length:16},()=>e(r(7),r(7),r(20))),k=r(4),opt=null;function visit(p,c,h){let u=p.at(-1);if(u===6){if(!opt||c<opt.cost||c===opt.cost&&(p.length<opt.path.length||p.length===opt.path.length&&p.join('')<opt.path.join('')))opt={cost:c,path:p};return}for(let [x,v,w] of E)if(x===u&&!p.includes(v)){visit([...p,v],c+w,h);if(h)visit([...p,v],c+Math.floor(w/2),h-1)}}visit([0],0,k);let before=JSON.stringify(E);eq(f(7,E,0,6,k),opt);eq(JSON.stringify(E),before)}`,
`let E=Array.from({length:19999},(_,i)=>e(i,i+1,3)),x=f(20000,E,0,19999,5);eq(x.cost,59987);eq(x.path.length,20000);a.ok(x.path.every((v,i)=>v===i))`]}
function files(id){
let [fn,spec,setup,pub,...hidden]=suite[id],name=fn.split('(')[0]
const tests=xs=>"const a=require('node:assert/strict'),eq=a.deepEqual,test=require('node:test'),f=require('./index')."+name+";\n"+xs.map((x,i)=>"test('case "+i+"',async()=>{"+setup+";\n"+x+"\n})").join('\n')
return {prompt:'Реализуй '+fn+' в index.js (именованный CommonJS экспорт). '+spec+' Только встроенные модули Node. Не меняй тесты и package.json. Проверь через node --test.',pub:tests([pub]),hidden:tests(hidden),src:'exports.'+name+' = function '+fn+' { throw Error("TODO") }\n'}}
export function fixture(id,out){
let x=files(id),d=path.join(out,'project');fs.mkdirSync(d,{recursive:true})
for(let [n,v] of Object.entries({'index.js':x.src,'public.test.js':x.pub,'package.json':'{"scripts":{"test":"node --test"}}','../prompt.txt':x.prompt}))fs.writeFileSync(path.join(d,n),v)
return x.prompt}
export function score(id,d,out){
let x=files(id),notes=[]
for(let [n,v] of [['public.test.js',x.pub],['package.json','{"scripts":{"test":"node --test"}}']])if(!fs.existsSync(path.join(d,n))||fs.readFileSync(path.join(d,n),'utf8')!==v)notes.push(n)
fs.writeFileSync(path.join(d,'public.test.js'),x.pub);fs.writeFileSync(path.join(d,'hidden.test.js'),x.hidden)
let r=spawnSync(process.execPath,['--test','--test-reporter=tap','public.test.js','hidden.test.js'],{cwd:d,encoding:'utf8',timeout:15000})
fs.writeFileSync(path.join(out,'grade.txt'),r.stdout+r.stderr)
return {Functional:r.status===0,PrecisionNotes:notes}}
