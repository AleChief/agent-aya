# Privacy policy of Agent aYa

Version of 11 December 2026 (plugin 0.0.175). Changes are published here with a new date. Русский текст - ниже.

Agent aYa runs on the user's own computer: a Claude Code plugin and three extensions of 1C:Accounting 3.0. The author runs no server
for it, collects nothing and receives no data of a base. The organization that uses Agent aYa is the operator of the personal data
in its base, or processes them on the operator's instruction, and decides what leaves the base. This text describes the program; it
is not a legal basis for processing.

**What is read.** The paired 1C infobase, in the user's own 1C session and within his rights, and the files the user puts into the
incoming folder of the base - to answer questions, run the agents and prepare drafts.

**What is sent.** The person's questions and the answers of 1C go to the model as the user's conversation in Claude Code - to
Anthropic under the user's own agreement (https://www.anthropic.com/legal/privacy), or to the API provider or gateway Claude Code is
set up for. What the person types, pastes or attaches in Claude goes as written: the bridge does not see it and masks nothing in
it. Passes of agents with the model, when the person enables them in 1C, send the same through `claude -p`. Before sending,
the bridge replaces personal data of people with labels such as `[ФИО-1]`: names and other fields of individuals, employees, contact
persons and 1C users; a counterparty or an organization that is an individual or a sole proprietor, where 1C names it by a reference
or a query selects its name as text; personal tax numbers, SNILS, phones, e-mails and passports in any text. The bridge keeps which
label stands for which value in memory only, while the session is open. The replacement is not guaranteed to be complete, and labels
are pseudonyms, not anonymisation: the accounting data (amounts, dates, documents, companies, contracts) goes as it is, and so may
personal data in free text (the name of a sole proprietor inside a payment purpose or a comment included), in the name of a file or
in an error message of 1C, and the path or server of the base. For a trial use a demo base without real data. Agent aYa itself sends
nothing anywhere else, the author included: its bridge listens on `127.0.0.1` only and makes no Internet requests of its own.

**What is stored.** On the computer, in the plugin's data folder: the link keys (encrypted with Windows DPAPI) and a journal of the
bridge's calls without values from the base (30 days by default). In the 1C base: the drafts, receipts and journals of Agent aYa,
until it is removed; at removal the installer saves them to the plugin's data folder. `claude plugin uninstall` deletes that folder.
Claude Code keeps the conversation, with the labels, by its own rules. The bridge stores no 1C credentials.

**Control.** Nothing is written to the books without the person's explicit «yes»; without it Agent aYa keeps only its own drafts
(unposted documents among them) and journals. The person can stop all agents in 1C, unpair the base and remove Agent aYa at any
time. For Russia (152-FZ): sending the conversation to Anthropic or another foreign recipient is a cross-border transfer; the legal
basis (article 6), localisation (article 18, part 5) and the terms of the transfer (article 12) are the operator's duties. Agent aYa
is a tool for accountants and is not directed to children; the operator answers for data of minors a base may hold.

**Contact.** The author holds no data of a base: requests of data subjects go to the organization that runs the base. Questions
about the plugin: https://github.com/AleChief/agent-aya/issues - never post data of a base there. A vulnerability or a leak: the
private «Report a vulnerability» of the repository (`SECURITY.md`).

---

# Политика конфиденциальности Agent aYa

Редакция от 11 декабря 2026 года (плагин 0.0.175). Изменения публикуются здесь с новой датой.

Agent aYa работает на компьютере пользователя: плагин Claude Code и три расширения 1С:Бухгалтерии предприятия 3.0. У автора нет
сервера, он ничего не собирает и данных базы не получает. Организация, которая пользуется Agent aYa, - оператор персональных данных
своей базы или обрабатывает их по поручению оператора; она решает, что уходит из базы. Этот текст описывает программу и правовым
основанием обработки не является.

**Что читается.** Связанная база 1С - в сеансе и в правах пользователя - и файлы, которые он кладёт в папку входящих: чтобы
отвечать на вопросы, вести агентов и готовить черновики.

**Что уходит.** Вопросы человека и ответы 1С уходят модели как разговор пользователя в Claude Code - Anthropic по договору
пользователя с ней или провайдеру API или шлюзу, на который настроен Claude Code. Что человек сам пишет, вставляет или прикладывает
в Claude, уходит как есть: мост этого не видит и ничего в нём не заменяет. Проходы агентов с моделью, если человек их включил
в 1С, отправляют то же через `claude -p`. Перед отправкой мост заменяет персональные данные людей метками вроде `[ФИО-1]`: имена и
другие поля физлиц, сотрудников, контактных лиц и пользователей 1С; контрагента или организацию - физлицо или ИП там, где 1С
называет их ссылкой или запрос выбрал название текстом; ИНН физлиц, СНИЛС, телефоны, почту и паспорта в любом тексте. Какая метка
какое значение заменяет, мост держит только в памяти, пока открыт сеанс. Полнота замены не гарантируется, и метки - псевдонимы, а не
обезличивание: данные учёта (суммы, даты, документы, организации, договоры) уходят как есть, как и персональные данные в свободном
тексте (в том числе название ИП внутри назначения платежа или комментария), имени файла или сообщении об ошибке 1С и путь или сервер
базы. Для пробы берите демо-базу без настоящих данных. Сам Agent aYa больше никуда ничего не отправляет, автору тоже: его мост
слушает только `127.0.0.1` и в интернет не обращается.

**Что хранится.** На компьютере, в папке данных плагина: ключи связи (DPAPI Windows) и журнал вызовов моста без значений из базы (по
умолчанию 30 дней). В базе 1С: черновики, квитанции и журналы Agent aYa - до его удаления; при удалении установщик сохраняет их в
папку данных плагина. `claude plugin uninstall` удаляет эту папку. Разговор с метками хранит Claude Code по своим правилам. Учётные
данные 1С мост не хранит.

**Управление.** Без явного «да» человека в учёт ничего не пишется; без него Agent aYa ведёт только свои черновики (среди них
непроведённые документы) и журналы. Человек в любой момент может остановить всех агентов в 1С, разорвать связь и удалить Agent aYa.
По 152-ФЗ передача разговора Anthropic или другому зарубежному получателю - трансграничная; основание обработки (статья 6),
локализация (часть 5 статьи 18) и условия передачи (статья 12) - обязанности оператора. Agent aYa - инструмент для бухгалтеров,
детям не адресован; за данные несовершеннолетних, которые могут быть в базе, отвечает оператор.

**Связь.** Автор данных базы не хранит: запросы субъектов персональных данных - к организации, которая ведёт базу. Вопросы о
плагине - https://github.com/AleChief/agent-aya/issues ; данные базы туда не пишите. Об уязвимости или утечке - закрытое
«Report a vulnerability» репозитория (`SECURITY.md`).
