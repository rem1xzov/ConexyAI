import fs from 'node:fs';
import path from 'node:path';
const read=p=>JSON.parse(fs.readFileSync(p,'utf8'));
const fmt=n=>n.toLocaleString('ru-RU',{maximumFractionDigits:2});
const names=['Conexy','OpenCode'];
function table(dir){
    const rows=read(path.join(dir,'scores.json'));
    const tasks=[...new Set(rows.map(r=>r.id))];
    for(const r of rows){
        if(r.model!=='deepseek-flash'||r.tokens!==r.input+r.output||r.errors.length)throw Error('Invalid run');
        if(r.who==='Conexy')r.seconds=read(path.join(dir,r.folder,'results.json'))[0].Seconds;
    }
    const pairs=tasks.map(id=>names.map(w=>rows.find(r=>r.id===id&&r.who===w)));
    if(pairs.some(pair=>pair.some(r=>!r)))throw Error('Missing pair');
    let text='| Задача | Conexy | Секунды | Токены | OpenCode | Секунды | Токены |\n|---|---|---:|---:|---|---:|---:|\n';
    for(const pair of pairs)text+='| '+pair[0].id+' | '+pair.map(r=>[r.pass?'✓':'✗',fmt(r.seconds),fmt(r.tokens)].join(' | ')).join(' | ')+' |\n';
    text+='\n| Метрика | Conexy | OpenCode |\n|---|---:|---:|\n';
    const stats=names.map(name=>{
        const data=rows.filter(r=>r.who===name);
        const sum=k=>data.reduce((s,r)=>s+r[k],0);
        const times=data.map(r=>r.seconds).sort((a,b)=>a-b);
        return {'Прошли проверки':data.filter(r=>r.pass).length,'Прошли без замечаний к объёму правок':data.filter(r=>r.pass&&r.precise).length,
        'Время, с':sum('seconds'),'Среднее, с':sum('seconds')/data.length,'Медиана, с':(times[Math.floor((times.length-1)/2)]+times[Math.floor(times.length/2)])/2,
        'Вызовы модели':sum('calls'),'Вход из кэша':sum('cached'),'Вход без кэша':sum('input')-sum('cached'),'Выход':sum('output'),'Общий расход':sum('tokens')};
    });
    for(const k of Object.keys(stats[0]))text+='| '+k+' | '+stats.map(s=>fmt(s[k])).join(' | ')+' |\n';
    return text;
}
const main=table('eval-results/paired-live');
const check=table('eval-results/paired-recheck');
fs.writeFileSync('HARNESS-BENCHMARK.md','# Conexy и OpenCode 1.18.7 на DeepSeek Flash\n\n'+
'По одному запуску на задачу. Одинаковые файлы, текст задания и проверяющий код. Порядок агентов чередовался. Оба клиента отправляли запросы через локальный прокси к deepseek-flash с отключённым thinking и лимитом 8192 токена на ответ. Токены суммированы по usage провайдера, включая все шаги и аудит. Время Conexy взято из встроенного Eval до внешней проверки, время OpenCode включает запуск CLI. Инструменты и политики оболочки различаются. Сбои инициализации CLI без токенов не учитываются.\n\n## Основной прогон\n\n'+main+
'\nВ follow-project-rules Conexy экспортировал функцию напрямую, а скрытый тест ожидал именованный экспорт по образцу соседнего модуля. OpenCode не сохранил CRLF в preserve-crlf-tabs. Обе реализации вышли за бюджет строк на этой задаче. В bug-from-symptom Conexy добавил тест вне разрешённого списка файлов.\n\n## Отдельная перепроверка после исправлений редактора и инструкций\n\n'+check+
'\nПерепроверка не заменяет результаты основной серии. Разница отдельных запусков включает случайность генерации и изменение доли кэшированных токенов. Набор проверяет небольшие проекты Node.js. Для оценки дизайна, длительных сессий и работы нескольких агентов нужны отдельные сценарии.\n');
