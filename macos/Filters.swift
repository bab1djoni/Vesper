import SwiftUI

struct Switcher:View {
    let title:String
    @Binding var on:Bool
    var body:some View {
        Button {withAnimation(.snappy(duration:0.18)){on.toggle()}} label:{
            HStack(spacing:8) {
                Capsule().fill(on ? Color.lilac : Color.white.opacity(0.18))
                    .frame(width:36,height:21)
                    .overlay(alignment:on ? .trailing : .leading) {
                        Circle().fill(on ? Color.dusk : .white).padding(3).frame(width:21)
                    }
                Text(title).font(.system(size:14,weight:.medium))
            }.contentShape(Rectangle())
        }.buttonStyle(.plain).accessibilityValue(on ? "Включено":"Выключено")
    }
}

struct FilterPanel:View {
    let anime:Bool
    let list:[Film]
    @State var draft:Criteria
    let apply:(Criteria)->Void
    let close:()->Void
    @State private var section=0
    @State private var yearStart=""
    @State private var yearEnd=""
    var genres:[String] {
        let options=anime ? ["Экшен","Приключения","Драма","Комедия","Фэнтези","Романтика","Школа","Сёнен","Спорт","Фантастика","Детектив","Триллер","Повседневность","Мистика","Сверхъестественное","Исторический","Меха","Психологическое"] : ["Боевик","Биография","Военный","Вестерн","Детектив","Детский","Документальный","Драма","Игра","История","Комедия","Концерт","Короткометражка","Криминал","Мелодрама","Мультфильм","Музыка","Мюзикл","Новости","Приключения","Реальное ТВ","Семейный","Спорт","Ток-шоу","Триллер","Ужасы","Фильм-нуар","Фантастика","Фэнтези"]
        return Set(options+list.flatMap(\.categories)+draft.include+draft.exclude).sorted()
    }
    var countries:[String] {
        Set(["Австралия","Аргентина","Бразилия","Великобритания","Германия","Индия","Испания","Италия","Канада","Китай","Корея Южная","Нидерланды","Польша","Россия","СССР","США","Турция","Франция","Швеция","Япония"]+list.flatMap(\.countries)+draft.yes+draft.no).sorted()
    }
    func cycle(_ value:String,_ positive:WritableKeyPath<Criteria,[String]>,_ negative:WritableKeyPath<Criteria,[String]>) {
        if draft[keyPath:positive].contains(value) {
            draft[keyPath:positive].removeAll{$0==value}
            draft[keyPath:negative].append(value)
        } else if draft[keyPath:negative].contains(value) {
            draft[keyPath:negative].removeAll{$0==value}
        } else {draft[keyPath:positive].append(value)}
    }
    func year(_ hint:String,_ text:Binding<String>)->some View {
        TextField(hint,text:text).textFieldStyle(.plain).monospacedDigit().frame(width:54).padding(9)
            .background(Color.dusk,in:.rect(cornerRadius:8))
            .onChange(of:text.wrappedValue){ text.wrappedValue=String(text.wrappedValue.filter(\.isNumber).prefix(4)) }
    }
    func commit() {
        guard !invalid else {return}
        var current = draft
        current.start=Int(yearStart) ?? 0
        current.end=Int(yearEnd) ?? 0
        apply(current)
    }
    var invalid:Bool {
        let a=Int(yearStart) ?? 0,b=Int(yearEnd) ?? 0
        return (!yearStart.isEmpty && a<1870) || (!yearEnd.isEmpty && b<1870) || b>0 && a>b
    }
    var body:some View {
        VStack(alignment:.leading,spacing:15) {
            HStack {
                Text("Сортировка").font(.headline)
                Spacer()
                ForEach(Array(["По умолчанию","Сначала новые","По рейтингу","По названию"].enumerated()),id:\.offset){ n,text in
                    Chip(text,selected:draft.sort==n){draft.sort=n}
                }
            }
            HStack(spacing:8){
                Text("Год").font(.headline)
                year("От",$yearStart)
                Text("—").foregroundStyle(Color.muted)
                year("До",$yearEnd)
                Spacer()
                Text("Рейтинг").font(.headline)
                ForEach([0,5,6,7,8,9],id:\.self) { n in
                    Chip(n==0 ? "Любой":"\(n)+",selected:draft.rating==n){draft.rating=n}
                }
            }
            if invalid {Text("Проверьте диапазон лет").foregroundStyle(Color.coral)}
            Divider()
            HStack {
                if anime { Text("Жанры").font(.headline) }
                else {
                    Chip("Жанры",selected:section==0){section=0}
                    Chip("Страны",selected:section==1){section=1}
                }
                Spacer()
                Text("Первый клик включает, второй исключает, третий сбрасывает")
                    .font(.caption).foregroundStyle(Color.muted)
            }
            LazyVGrid(columns:[GridItem(.adaptive(minimum:168),spacing:7)],spacing:7) {
                ForEach(section==0 ? genres:countries,id:\.self) { name in
                    let pos:WritableKeyPath<Criteria,[String]> = section==0 ? \.include:\.yes
                    let neg:WritableKeyPath<Criteria,[String]> = section==0 ? \.exclude:\.no
                    Chip(name,selected:draft[keyPath:pos].contains(name),excluded:draft[keyPath:neg].contains(name)){
                        cycle(name,pos,neg)
                    }
                }
            }
            HStack {
                Switcher(title:"Скрыть просмотренное",on:$draft.fresh)
                Spacer()
                Button("Сбросить"){draft=Criteria();yearStart="";yearEnd="";apply(draft)}.buttonStyle(ActionStyle())
                Button("Готово"){commit();close()}
                    .buttonStyle(ActionStyle(primary:true)).disabled(invalid)
            }
        }.padding(20).background(Color.panel,in:.rect(cornerRadius:16))
        .onChange(of:draft){commit()}
        .onChange(of:yearStart){commit()}
        .onChange(of:yearEnd){commit()}
        .onAppear {yearStart=draft.start>0 ? String(draft.start):"";yearEnd=draft.end>0 ? String(draft.end):""}
    }
}
