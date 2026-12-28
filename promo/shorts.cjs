const fs=require('fs'),{spawnSync}=require('child_process');
const s=fs.readFileSync('movie.js','utf8');
for(const [i,[seq,labels]] of [
[[1,2,3,4,5],['Сайт с телефона?','Даю доступ','Код пишется на ПК','Проверяем кнопку','Готово в чате']],
[[4,1,3,4],['Кнопка работает?','Прошу проверить','Агент пишет код','Раздел открылся']],
[[2,1,2,5],['Кто даёт доступ?','Выбираю свой ПК','Разрешаю разово','Получаю отчёт']]
].entries()){
let code=s.slice(0,s.indexOf('let p=spawn')).replace(/fs.writeFileSync\('beat.raw'.*/,'').replace('1280,720','1080,1920')+
s.slice(s.indexOf('let p=spawn'),s.indexOf('for(let i=0;i<720')).replace('1280x720','1080x1920').replace('ConexyAI.mp4','TikTok-'+(i+1)+'.mp4').replace('veryfast','veryfast').replace('-c:a','-shortest -c:a').replace('16 -pix','19 -pix')+
`for(let i=0;i<${seq.length*72};i++){let n=Math.floor(i/72),m=${JSON.stringify(seq)}[n],t=i/24,u=i%72/72*5,e=ease(u*3),g=c.createRadialGradient(540,950,10,540,950,1050);g.addColorStop(0,'#692b4b');g.addColorStop(1,'#0e0e12');box(0,0,1080,1920,0,g);
c.drawImage(logo,80,175,65,65);txt('ConexyAI',166,225,47,white,600,'Georgia');
let title=${JSON.stringify(labels)}[n];c.save();c.font='bold 80px Arial';c.scale(Math.min(1,930/c.measureText(title).width),1);txt(title,76,380-20*e,78,white,700,'Arial');c.restore();
txt('conexyai.ru',80,1530,66,pink);txt('Анимированный пример',82,1590,30,grey);box(80,1640,900,5,2,'#483340');box(80,1640,900*i/${seq.length*72},5,2,pink);
c.save();c.translate(520,935+38*(1-e));let scale=(m==3||m==4?1.46:1.55)+u*.012;c.scale(scale,scale);
`+s.slice(s.indexOf('function frame'),s.indexOf("c.restore();txt('0'+"))+'c.restore();'+s.slice(s.indexOf('if(!p.stdin.write'));
let r=spawnSync(process.execPath,['-e',code],{stdio:'inherit'});if(r.status)process.exit(1)
}

