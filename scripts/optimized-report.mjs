import fs from 'node:fs';
import path from 'node:path';

const read=file=>JSON.parse(fs.readFileSync(file,'utf8'));
const fmt=n=>n.toLocaleString('ru-RU',{maximumFractionDigits:2});
function series(folder,who) {
    const dir=path.join('eval-results',folder);
    const rows=read(path.join(dir,'scores.json')).filter(r=>r.who===who);
    for(const r of rows){
        if(r.model!=='deepseek-flash'||r.tokens!==r.input+r.output||r.errors.length)throw Error('Invalid usage');
        const base=path.join(dir,r.folder);
        const grade=who==='Conexy'?read(path.join(base,'results.json'))[0]:read(path.join(base,'score.json'));
        if(who==='Conexy') r.seconds=grade.Seconds;
        r.notes=grade.PrecisionNotes;
        r.fail=grade.Failures;
    }
    return rows;
}
function stats(rows){
    const sum=k=>rows.reduce((s,r)=>s+r[k],0);
    const times=rows.map(r=>r.seconds).sort((a,b)=>a-b);
    const mid=times.length/2;
    return {
        'Выполнено':rows.filter(r=>r.pass).length,
        'Выполнено в пределах правок':rows.filter(r=>r.pass&&r.precise).length,
        'Итого, с':sum('seconds'),
        'Среднее, с':sum('seconds')/rows.length,
        'Медиана, с':(times[Math.floor(mid)]+times[Math.ceil(mid)-1])/2,
        'Вызовы модели':sum('calls'),
        'Вход из кэша':sum('cached'),
        'Вход без кэша':sum('input')-sum('cached'),
        'Выход':sum('output'),
        'Всего токенов':sum('tokens'),
        'По весам Conexy':Math.round(sum('input')-0.98*sum('cached')+4*sum('output'))
    };
}
const old=series('paired-live','Conexy'), now=series('paired-optimized','Conexy'), oc=series('paired-optimized','OpenCode');
const final=series('paired-final','Conexy');
const ids=old.map(r=>r.id);
if(ids.length!==8||[now,final,oc].some(rows=>rows.length!==8||!ids.every(id=>rows.some(r=>r.id===id))))throw Error('Incomplete pairs');
const columns=[old,now,final,oc].map(stats);
let md='# Сравнение на DeepSeek Flash после оптимизации\n\n';
md+='Восемь задач Node.js, по одному запуску агента на задачу в каждой серии. В новой парной серии сравнивались Conexy после основной оптимизации и OpenCode. Финальная сборка Conexy дополнительно прошла весь набор после исправления аргументов редактора, повторных сообщений и распознавания завершения. Результаты всех серий приведены отдельно.\n\n';
md+='| Метрика | Conexy до | Conexy в паре | Conexy финал | OpenCode 1.18.7 |\n|---|---:|---:|---:|---:|\n';
for(const k of Object.keys(columns[0]))md+='| '+k+' | '+columns.map(c=>fmt(c[k])).join(' | ')+' |\n';
md+='\n## По задачам\n\nВ каждой ячейке указаны результат проверки, секунды и токены.\n\n| Задача | Conexy до | Conexy в паре | Conexy финал | OpenCode |\n|---|---:|---:|---:|---:|\n';
for(const id of ids){
    md+='| '+id+' | '+[old,now,final,oc].map(rows=>rows.find(r=>r.id===id)).map(r=>(r.pass?'✓':'✗')+' · '+fmt(r.seconds)+' · '+fmt(r.tokens)).join(' | ')+' |\n';
}
md+='\n## Замечания проверяющего к новой серии\n\n';
for(const r of final)r.who='Conexy (финал)';
const notes=[...now,...final,...oc].filter(r=>!r.pass||!r.precise);
for(const r of notes)md+='- '+r.who+' · '+r.id+' — '+[...r.fail,...r.notes].map(t=>t.split('\n')[0].slice(0,115)).join(', ')+'\n';
if(!notes.length)md+='Все задачи прошли без замечаний.\n';
md+='\n## Методика\n\nОдинаковые исходники, запросы и проверки. Локальный прокси принудительно задаёт deepseek-flash, thinking выключен, до 8192 токенов ответа на запрос. Расход суммируется по usage провайдера, включая аудит. В парной серии порядок агентов чередуется. В финальной проверке запускался только Conexy. Время Conexy измеряется до внешней проверки, время OpenCode включает запуск CLI. Инструменты и разрешённые команды отличаются. Для сравнения по весам Conexy вход без кэша учитывается с весом 1, кэш с весом 0,02 и выход с весом 4 по appsettings.json. Фактический счёт провайдера не измерялся. Один прогон не устанавливает статистическую эквивалентность качества.\n';
fs.writeFileSync('HARNESS-OPTIMIZED.md',md);
console.table(columns);
