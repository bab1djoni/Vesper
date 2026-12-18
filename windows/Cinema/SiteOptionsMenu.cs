namespace Vesper;

// Runs in the same frame as the video. The site's buttons own the actual
// stream changes, including any reordering of voices after a quality change.
internal static class SiteOptionsMenu
{
    internal const string Script = """
        const optionsButton=mkbtn('vesper-options','<path d="M3 7h3m4 0h11M3 17h11m4 0h3"/><circle cx="8" cy="7" r="2.5"/><circle cx="16" cy="17" r="2.5"/>','Качество и озвучка');
        const caption=document.createElement('span');
        caption.textContent='Качество и озвучка';
        optionsButton.append(caption);
        optionsButton.setAttribute('aria-expanded','false');
        optionsButton.setAttribute('aria-controls','vesper-choices');
        row.insertBefore(optionsButton,fullscreen);
        const choices=document.createElement('section');
        choices.id='vesper-choices';
        choices.hidden=true;
        choices.setAttribute('aria-label','Качество и озвучка');
        ui.appendChild(choices);
        style.textContent+=[
          '#vesper-choices:not([hidden]){position:absolute;display:block;right:var(--pad);bottom:104px;width:min(395px,92vw);max-height:calc(100vh - 155px);overflow:auto;overscroll-behavior:contain;padding:16px;border:1px solid #ffffff30;border-radius:16px;background:__THEME_DRAWER__f7;color:__THEME_PAPER__;box-shadow:0 10px 32px #0007;font:14px/1.4 "Segoe UI",sans-serif;pointer-events:auto!important;text-align:left;scrollbar-color:#555 transparent;scrollbar-width:thin}',
          '#vesper-choices h3{margin:0 0 8px;color:__THEME_MUTED__;font:600 13px "Segoe UI",sans-serif}',
          '#vesper-choices div{display:flex;flex-wrap:wrap;gap:6px}',
          '#vesper-choices div+h3{margin-top:16px}',
          '#vesper-choices button{display:block;cursor:pointer;text-align:left;height:auto;max-width:100%;overflow-wrap:anywhere;padding:10px 12px;border-radius:9px;background:#ffffff0d;font:500 14px "Segoe UI",sans-serif}',
          '#vesper-choices button[data-kind=audio]{display:flex;justify-content:space-between;width:100%}',
          '#vesper-choices button[data-kind=audio] small{font-size:12px;opacity:.72;flex:none}',
          '#vesper-choices button[data-kind=quality]{flex:1;padding:9px 5px;text-align:center;min-width:49px}',
          '#vesper-choices button:hover{background:#ffffff20}',
          '#vesper-choices button[aria-pressed=true]{color:var(--beam);background:#ffb37524;box-shadow:inset 0 0 0 1px #ffb37577}',
          '#vesper-choices button:focus-visible,#vesper-options:focus-visible{outline:2px solid white!important;outline-offset:1px!important}'
        ].join('');
        const siteButton=()=> (video.closest('.video-js')||document).querySelector('.vjs-quality-button:not(:disabled)');
        const drawer=()=>document.querySelector('.vjs-settings-popup:not(.vjs-zoom-popup)');
        const activeOption=b=>b.matches('.vjs-quality-option-active,.vjs-audio-option-active');
        const optionLabel=b=>{
            const parts=b.querySelectorAll(':scope > .vjs-button-option-text,:scope > .vjs-button-option-text-stream');
            return (parts.length ? Array.from(parts,x=>x.textContent.trim()).join(' ') : b.textContent).trim().replace(/\s+/g,' ');
        };
        let refreshTimer, lastRows=[];
        function refreshChoices(){
            const popup=drawer(), rows=[];
            for(const kind of ['quality','audio']){
                const selector=kind==='quality'?'button.vjs-quality-option:enabled':
                    'button.vjs-audio-option:enabled:not(.vjs-audio-option-error):not(.vjs-aspect-ratio-option)';
                for(const node of popup?.querySelectorAll(selector)||[]){
                    const label=optionLabel(node);
                    if(label) rows.push({node,kind,label,active:activeOption(node)});
                }
            }
            if(rows.length===lastRows.length && rows.every((r,i)=>r.node===lastRows[i].node &&
                r.label===lastRows[i].label && r.active===lastRows[i].active))return;
            lastRows=rows;
            const focused=choices.contains(document.activeElement);
            choices.replaceChildren();
            if(!rows.length)choices.textContent='Для этого видео пока нет вариантов. Можно закрыть меню и попробовать ещё раз.';
            for(const kind of ['quality','audio']){
                const group=rows.filter(r=>r.kind===kind);
                if(!group.length)continue;
                const title=document.createElement('h3'),list=document.createElement('div');
                title.textContent=kind==='quality'?'Качество':group.some(r=>r.active)?'Озвучка':'Выберите озвучку для запуска';
                choices.append(title,list);
                for(const row of group){
                    const item=document.createElement('button');
                    item.type='button';
                    item.dataset.kind=kind;
                    const name=row.node.querySelector(':scope > .vjs-button-option-text')?.textContent.trim();
                    const detail=row.node.querySelector(':scope > .vjs-button-option-text-stream')?.textContent.trim();
                    item.title=row.label;
                    item.setAttribute('aria-label',row.label);
                    if(kind==='quality' && /^\d{3,4}$/.test(name))item.textContent=name+'p';
                    else if(kind==='audio' && name && detail){
                        item.textContent=name;
                        const info=document.createElement('small');
                        info.textContent=detail.replace(/^\d+\s+(?=HLS|DASH|mp4)/i,'');
                        item.append(info);
                    }else item.textContent=row.label;
                    item.setAttribute('aria-pressed',String(row.active));
                    item.onclick=()=>{
                        if(choices.hidden || !drawer()?.contains(row.node) || row.node.disabled ||
                           optionLabel(row.node)!==row.label){refreshChoices();return;}
                        if(!activeOption(row.node))row.node.click();
                        if(kind==='audio'){closeOptions();return;}
                        if(!drawer())siteButton()?.click();
                        refreshChoices();
                    };
                    list.appendChild(item);
                }
            }
            if(focused)choices.querySelector('button[aria-pressed=true]')?.focus();
        }
        function closeOptions(){
            if(choices.hidden)return false;
            clearInterval(refreshTimer);
            choices.hidden=true;
            choices.replaceChildren();
            lastRows=[];
            optionsButton.setAttribute('aria-expanded','false');
            const popup=drawer();
            if(popup)(popup.querySelector('.vjs-settings-closeBtn')||siteButton())?.click();
            optionsButton.focus();
            show();
            return true;
        }
        optionsButton.onclick=e=>{
            e.stopPropagation();
            if(closeOptions())return;
            choices.hidden=false;
            optionsButton.setAttribute('aria-expanded','true');
            show();
            if(!drawer())siteButton()?.click();
            choices.textContent='Пока нет доступных вариантов качества и озвучки.';
            refreshChoices();
            refreshTimer=setInterval(refreshChoices,300);
            (choices.querySelector('button[aria-pressed=true]')||choices.querySelector('button'))?.focus();
        };
        choices.addEventListener('click',e=>e.stopPropagation());
        document.addEventListener('pointerdown',e=>{
            if(!choices.contains(e.target)&&!optionsButton.contains(e.target))closeOptions();
        },true);
        function optionsKey(e){
            if(e.key==='Escape'&&closeOptions())return true;
            if(choices.hidden || !['ArrowUp','ArrowDown','ArrowLeft','ArrowRight','Tab'].includes(e.key))return false;
            const buttons=Array.from(choices.querySelectorAll('button'));
            if(e.key==='Tab')buttons.unshift(optionsButton);
            if(!buttons.length)return false;
            const next=e.key==='ArrowUp'||e.key==='ArrowLeft'||e.shiftKey?-1:1;
            buttons[(buttons.indexOf(document.activeElement)+next+buttons.length)%buttons.length].focus();
            return true;
        }
        """;
}
