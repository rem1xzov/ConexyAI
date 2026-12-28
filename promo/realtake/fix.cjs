const fs=require("fs"),{spawn}=require("child_process"),start=Date.now();
let prompt="На ширине 390 px текст альбома наезжает на цену. Исправь CSS карточек и проверь корзину. Сначала обязательно прочитай index.html через file_read. Не запускай сервер. Сохрани дизайн."; 
fs.writeFileSync('fix.txt',prompt);
let p=spawn(process.env.USERPROFILE+'/Downloads/conexy.exe',['-p',prompt,'--dir',process.cwd()+'/fix','--agent','coder','--no-hooks','--timeout','480','--output-format','stream-json'],{cwd:'fix',windowsHide:true});
for(let stream of ['stdout','stderr'])p[stream].setEncoding('utf8').on('data',s=>fs.appendFileSync('fix.log',JSON.stringify([Date.now()-start,stream,s])+'\n'));
p.on('close',code=>console.log(code,Date.now()-start))
p.stdin.end();

