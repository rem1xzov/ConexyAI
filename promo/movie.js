const {createCanvas,loadImage}=require('@napi-rs/canvas'),fs=require('fs'),ff=require('ffmpeg-static'),{spawn}=require('child_process');
let a=createCanvas(1280,720),c=a.getContext('2d'),pink='#ff93b9',white='#fff7f2',grey='#bcb6c1',mint='#84e7bf',ink='#101014',cl=x=>Math.min(1,Math.max(0,x)),ease=x=>1-(1-cl(x))**3;
function box(x,y,w,h,r,f){c.fillStyle=f;c.beginPath();c.roundRect(x,y,w,h,r);c.fill()}
function txt(s,x,y,n,f=white,b=600,font='Segoe UI'){c.font=b+' '+n+'px "'+font+'"';c.fillStyle=f;c.fillText(s,x,y)}
let sound=Buffer.alloc(48000*2*30)
for(let i=0;i<sound.length/2;i++){let t=i/48000,u=t%.5,v=t%2.5,h=[138.59,110,164.81,123.47][Math.floor(t/2.5)%4],j=t%.25,S=Math.sin,z=.23*S(6.283*(49*u-1.6*Math.exp(-42*u)))*Math.exp(-14*u)+.13*S(3.14159*h*t)*Math.exp(-2*u)+.045*(Math.random()-.5)*Math.exp(-55*j)+.12*S(6.283*h*[2,3,4,6,3,4,2,3,4,3][Math.floor(v*4)]*j)*Math.exp(-10*j)*cl(j*180);for(let k of [1,1.5,2,2.25])z+=.055*S(6.283*h*k*v)*Math.exp(-.9*v)*cl(v*8);sound.writeInt16LE(z*30000*cl(30-t),i*2)}
fs.writeFileSync('beat.raw',sound);
(async()=>{let [mob,web,logo]=await Promise.all(['390.png','1200.png','../frontend/public/apple-touch-icon.png'].map(x=>loadImage(x)));
let p=spawn(ff,'-loglevel error -y -f rawvideo -pix_fmt rgba -s 1280x720 -r 24 -i pipe:0 -f s16le -ar 48000 -ac 1 -i beat.raw -c:v libx264 -preset veryfast -crf 16 -pix_fmt yuv420p -c:a aac -movflags +faststart ConexyAI.mp4'.split(' '),{stdio:['pipe','inherit','inherit']});
for(let i=0;i<720;i++){let t=i/24,m=Math.floor(t/5),u=t%5,e=ease(u*2.3),g=c.createRadialGradient(960+100*Math.sin(t),320,10,940,320,720);g.addColorStop(0,'#692b4b');g.addColorStop(.6,'#261824');g.addColorStop(1,'#0e0e12');box(0,0,1280,720,0,g);
c.drawImage(logo,68,54,46,46);txt('ConexyAI',126,88,30,white,600,'Georgia');
let titles=[['Задача с телефона.','Работа на ПК.'],['Выберите','«Мой ПК»'],['Подтвердите','в чате'],['Агент пишет','код на ПК'],['И проверяет','сайт в деле'],['Ваш агент.','На связи.']][m];
c.save();c.translate(0,30*(1-e));c.globalAlpha=e;
txt(['ANDROID    /    WEB','ANDROID    /    АГЕНТ','МОЙ ПК    /    ДОСТУП','DESKTOP    /    CLI','DESKTOP    /    COMPUTER USE','CONEXYAI'][m],72,244,17,pink,700);
txt(titles[0],68,322,m?60:48);txt(titles[1],68,393,m?60:48,pink);
txt(['Один агент в приложении и браузере.','Поручите агенту собрать страницу.','Вы решаете, разрешить ли действие.','Следите за работой в консоли.','Открывает страницу и нажимает кнопку.','conexyai.ru    /    conexy.ru'][m],72,458,m==5?30:22,white,400);c.restore();
c.save();c.translate(930+65*(1-e),358);let scale=.965+.045*u/5;c.scale(scale,scale);
function frame(w,h,r){box(-w/2-3,-h/2-3,w+6,h+6,r+3,'#84747f');box(-w/2,-h/2,w,h,r,ink)}
function tap(x,y,time){let d=u-time;if(d>=0&&d<.65){c.save();c.globalAlpha=1-d/.65;box(x-24-d*42,y-24-d*42,48+d*84,48+d*84,80,pink);c.restore()}}
function phone(){frame(300,622,36);c.save();c.beginPath();c.roundRect(-144,-305,288,610,31);c.clip();c.drawImage(mob,-144,-305,288,610);c.restore()}
if(!m){frame(616,412,16);txt('●   ●   ●                  conexyai.ru',-282,-179,14,grey);c.drawImage(web,-304,-164,608,365);c.translate(-201,78+65*(1-ease(u-.35)));c.scale(.65,.65);phone()}
if(m==1||m==2){phone();box(-140,-293,280,514,18,'#0d0e10');txt('☰     Агент',-121,-261,19);box(-122,-224,244,48,16,'#242329');txt('●   Мой ПК      /      Laptop',-105,-194,16,mint);tap(-46,-200,.6);
let q=m==2?100:Math.floor(25*Math.max(0,u-1));if(q){box(-106,-136,230,102,19,'#522b40');['Собери лендинг','для студии Forma.','Проверь кнопку.'].forEach((s,k)=>txt(s.slice(0,Math.max(0,q-k*18)),-89,-108+k*27,18))}
if(m==1)tap(111,274,3.55);
if(m==2){txt('ConexyAI',-120,14,21,pink);txt('Создать index.html',-120,54,19);txt('в папке Forma?',-120,81,19);box(-120,115,240,48,24,u<2.6?pink:mint);txt(u<2.6?'Разрешить один раз':'✓   Разрешено',u<2.6?-88:-64,146,17,ink);tap(25,135,2.45);if(u>3)txt('Работаю на Laptop…',-120,205,17,grey)}}
if(m==3||m==4){frame(610,426,18);txt('●   ●   ●',-280,-179,15,pink);txt(m==3?'ConexyAI Desktop   /   Forma':'localhost   /   Forma',-122,-179,16,grey);
if(m==3){['> conexy','  Задача с телефона','› Создаю index.html','  <h1>Forma</h1>','  <a href="#work">Проекты</a>','✓ Страница создана','› Открываю браузер…'].forEach((s,k)=>txt(s.slice(0,Math.max(0,Math.floor((u-k*.63)*56))),-274,-111+45*k,23,[pink,grey,white,mint,mint,white,pink][k],400,'Consolas'))}
else{box(-298,-153,596,358,12,'#f5eadd');let d=ease((u-2.45)*2);c.save();c.beginPath();c.rect(-298,-153,596,358);c.clip();c.translate(0,-358*d);
for(let k=0;k<2;k++){txt(k?'Проекты':'Forma',-265,-26+358*k,k?54:68,ink,700);txt(k?'01    /    Орбита':'Студия дизайна',-260,16+358*k,23,ink);for(let l=0;l<19;l++){c.save();c.translate(145,28+358*k);c.rotate(l*.14+t*.25);c.strokeStyle=k?'#6250eb':'#f54e28';c.lineWidth=5;c.beginPath();c.ellipse(0,0,131,54,0,0,7);c.stroke();c.restore()}}
box(-260,75,180,51,26,ink);txt('Проекты   ↗',-229,108,20);c.restore();let r=ease((u-.4)/1.9);txt('➤',170-310*r,-65+184*r,35,'#eb588a');tap(-133,105,2.3);if(u>3.25){box(-265,84,255,54,27,ink);txt('✓   Раздел открылся',-242,119,20,mint)}}}
if(m==5){phone();box(-117,-298,192,30,10,'#0d0e10');txt('Агент',-102,-281,15);box(-139,-265,278,484,0,'#0d0e10');txt('●   Мой ПК',-115,-215,19,mint);txt('Готово',-116,-137,35);txt('Страница создана.',-115,-90,20);txt('Кнопка «Проекты»',-115,-55,20);txt('открывает раздел.',-115,-27,20);box(-116,25,232,133,16,'#f5eadd');txt('Forma',-98,105,40,ink);box(42,59,61,61,32,'#f54e28')}
c.restore();txt('0'+(m+1)+'   /   06',72,645,16,grey);txt('Анимированный пример',184,645,15,grey,400);box(72,669,1136,3,1,'#47404a');box(72,669,1136*t/30,3,1,pink);
if(i%120==93)fs.writeFileSync('shot'+m+'.png',a.toBuffer('image/png'));if(!p.stdin.write(a.data()))await new Promise(r=>p.stdin.once('drain',r))}
p.stdin.end()})()

