const fs=require("fs"),{spawn}=require("child_process"),start=Date.now();
let prompt="Сделай с нуля мобильный сайт винилового магазина ИГЛА. Крупная реалистичная вращающаяся пластинка с оранжевой этикеткой, кремовый фон, смелая типографика. Три альбома. По клику на альбом меняй пластинку и цену. Сделай рабочую корзину с итогом. Всё в index.html, без библиотек.";
fs.writeFileSync('prompt.txt',prompt);
let p=spawn(process.env.USERPROFILE+'/Downloads/conexy.exe',['-p',prompt,'--dir',process.cwd()+'/site','--agent','coder','--no-hooks','--timeout','480','--output-format','stream-json'],{cwd:'site',windowsHide:true});
for(let stream of ['stdout','stderr'])p[stream].setEncoding('utf8').on('data',s=>fs.appendFileSync('run.log',JSON.stringify([Date.now()-start,stream,s])+'\n'));
p.on('close',code=>console.log(code,Date.now()-start))
p.stdin.end();
