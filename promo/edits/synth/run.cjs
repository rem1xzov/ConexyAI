const fs=require("fs"),{spawn}=require("child_process"),start=Date.now();
let prompt="Создай в index.html автономный красивый рабочий синтезатор WAVEFORM 01 для квадратного экрана 900x900, весь инструмент занимает весь кадр без прокрутки. Как дорогой студийный прибор: чёрный матовый корпус, белая жирная типографика, тонкие шкалы, винты, серебристые объёмные ручки. Главный акцент — огромный OLED дисплей на полэкрана с постоянно движущимся объёмным рельефом из 65 тонких светящихся линий, как горы из волн, перспектива, градиент электрик голубой в фиолетовый на чёрном Canvas. Внизу полноценная реалистичная клавиатура рояля с чёрными и белыми клавишами, при игре подсветка, смена ноты на экране, WebAudio звук и всплеск волн. Рабочие пресеты. Никаких внешних ресурсов. Сразу напиши файл через file_write, после записи остановись, проверю сам, без команд и серверов.";
fs.writeFileSync('prompt.txt',prompt);
let p=spawn(process.env.USERPROFILE+'/Downloads/conexy.exe',['-p',prompt,'--dir',process.cwd()+'/site','--agent','coder','--no-hooks','--timeout','480','--output-format','stream-json'],{cwd:'site',windowsHide:true});
for(let stream of ['stdout','stderr'])p[stream].setEncoding('utf8').on('data',s=>fs.appendFileSync('run.log',JSON.stringify([Date.now()-start,stream,s])+'\n'));
p.on('close',code=>console.log(code,Date.now()-start))
p.stdin.end();

