// SPDX-License-Identifier: MIT
// What a player reads around the text window, in the languages the game ships.
namespace Kiln;

internal static class TextTexts
{
    internal static readonly UiText Confirm = UiText.Of(
        ("en", "Write"), ("de", "Schreiben"), ("fr", "Écrire"), ("es", "Escribir"), ("pt", "Escrever"), ("it", "Scrivi"), ("pl", "Napisz"),
        ("ru", "Написать"), ("ja", "書く"), ("ko", "쓰기"), ("zh", "写下"), ("zh-tw", "寫下"), ("uk", "Написати"), ("tr", "Yaz"), ("th", "เขียน"));

    internal static readonly UiText Cancel = UiText.Of(
        ("en", "Cancel"), ("de", "Abbrechen"), ("fr", "Annuler"), ("es", "Cancelar"), ("pt", "Cancelar"), ("it", "Annulla"), ("pl", "Anuluj"),
        ("ru", "Отмена"), ("ja", "キャンセル"), ("ko", "취소"), ("zh", "取消"), ("zh-tw", "取消"), ("uk", "Скасувати"), ("tr", "İptal"), ("th", "ยกเลิก"));

    // {0}: letters written, {1}: how many it takes
    internal static readonly UiText Letters = UiText.Of(
        ("en", "{0} of {1} letters"), ("de", "{0} von {1} Zeichen"), ("fr", "{0} caractères sur {1}"), ("es", "{0} de {1} caracteres"),
        ("pt", "{0} de {1} caracteres"), ("it", "{0} caratteri su {1}"), ("pl", "Znaki: {0} z {1}"), ("ru", "Символов: {0} из {1}"),
        ("ja", "{0}/{1}文字"), ("ko", "{0}/{1}자"), ("zh", "{0}/{1}个字符"), ("zh-tw", "{0}/{1}個字元"), ("uk", "Символів: {0} з {1}"),
        ("tr", "{0}/{1} karakter"), ("th", "{0}/{1} ตัวอักษร"));

    // The buttons of the text window. English until the texts of 1.0 are translated together: not in All.
    internal static readonly UiText Left = UiText.Of(("en", "Left")), Center = UiText.Of(("en", "Center")), Right = UiText.Of(("en", "Right")),
        Bold = UiText.Of(("en", "Bold")), Italic = UiText.Of(("en", "Italic")), List = UiText.Of(("en", "List")),
        AsTheSign = UiText.Of(("en", "As the sign")), OtherPaint = UiText.Of(("en", "Other paint")),
        TooManyTags = UiText.Of(("en", "Too much formatting for this sign: take some of it away."));

    internal static readonly UiText NotAllowed = UiText.Of(
        ("en", "You can't write here."), ("de", "Du kannst hier nichts schreiben."), ("fr", "Vous ne pouvez pas écrire ici."),
        ("es", "No puedes escribir aquí."), ("pt", "Não podes escrever aqui."), ("it", "Non puoi scrivere qui."), ("pl", "Nie możesz tu pisać."),
        ("ru", "Здесь нельзя писать."), ("ja", "ここには書けません。"), ("ko", "여기에는 쓸 수 없습니다."), ("zh", "你不能在这里写字。"), ("zh-tw", "你不能在這裡寫字。"),
        ("uk", "Тут не можна писати."), ("tr", "Buraya yazamazsın."), ("th", "คุณเขียนตรงนี้ไม่ได้"));

    internal static readonly UiText Unknown = UiText.Of(
        ("en", "The server can't tell right now whether you may write here. Try again."),
        ("de", "Der Server kann gerade nicht feststellen, ob du hier schreiben darfst. Versuch es noch einmal."),
        ("fr", "Le serveur ne peut pas vérifier pour l'instant si vous pouvez écrire ici. Réessayez."),
        ("es", "El servidor no puede comprobar ahora si puedes escribir aquí. Inténtalo de nuevo."),
        ("pt", "O servidor não consegue verificar agora se podes escrever aqui. Tenta de novo."),
        ("it", "Il server non può verificare ora se puoi scrivere qui. Riprova."),
        ("pl", "Serwer nie może teraz sprawdzić, czy możesz tu pisać. Spróbuj ponownie."),
        ("ru", "Сервер сейчас не может проверить, можно ли вам здесь писать. Попробуйте ещё раз."),
        ("ja", "ここに書けるかどうかをサーバーが確認できません。もう一度試してください。"),
        ("ko", "여기에 쓸 수 있는지 서버가 지금 확인할 수 없습니다. 다시 시도하세요."),
        ("zh", "服务器暂时无法确认你能否在这里写字。请重试。"),
        ("zh-tw", "伺服器暫時無法確認你能否在這裡寫字。請再試一次。"),
        ("uk", "Сервер зараз не може перевірити, чи можна вам тут писати. Спробуйте ще раз."),
        ("tr", "Sunucu şu anda buraya yazıp yazamayacağını kontrol edemiyor. Tekrar dene."),
        ("th", "ตอนนี้เซิร์ฟเวอร์ตรวจสอบไม่ได้ว่าคุณเขียนตรงนี้ได้หรือไม่ ลองอีกครั้ง"));

    internal static readonly UiText TooFar = UiText.Of(
        ("en", "You are too far away to write here."), ("de", "Du bist zu weit weg, um hier zu schreiben."), ("fr", "Vous êtes trop loin pour écrire ici."),
        ("es", "Estás demasiado lejos para escribir aquí."), ("pt", "Estás demasiado longe para escrever aqui."), ("it", "Sei troppo lontano per scrivere qui."),
        ("pl", "Jesteś za daleko, żeby tu pisać."), ("ru", "Вы слишком далеко, чтобы писать здесь."), ("ja", "遠すぎて書けません。"), ("ko", "너무 멀어서 쓸 수 없습니다."),
        ("zh", "你离得太远，无法书写。"), ("zh-tw", "你離得太遠，無法書寫。"), ("uk", "Ви занадто далеко, щоб писати тут."), ("tr", "Buraya yazmak için çok uzaktasın."),
        ("th", "คุณอยู่ไกลเกินกว่าจะเขียนได้"));

    internal static readonly UiText Gone = UiText.Of(
        ("en", "There is nothing to write on any more."), ("de", "Hier ist nichts mehr, worauf du schreiben kannst."), ("fr", "Il n'y a plus rien sur quoi écrire."),
        ("es", "Ya no hay nada sobre lo que escribir."), ("pt", "Já não há nada onde escrever."), ("it", "Non c'è più nulla su cui scrivere."),
        ("pl", "Nie ma już na czym pisać."), ("ru", "Писать больше не на чем."), ("ja", "書く対象がなくなりました。"), ("ko", "쓸 대상이 사라졌습니다."),
        ("zh", "可以写字的东西已经不在了。"), ("zh-tw", "可以寫字的東西已經不在了。"), ("uk", "Більше немає на чому писати."), ("tr", "Artık yazılacak bir şey yok."),
        ("th", "ไม่มีสิ่งที่จะเขียนแล้ว"));

    internal static readonly UiText Closed = UiText.Of(
        ("en", "This window has been open too long. Copy your text and use the sign again."),
        ("de", "Dieses Fenster war zu lange offen. Kopiere deinen Text und benutze das Schild noch einmal."),
        ("fr", "Cette fenêtre est restée ouverte trop longtemps. Copiez votre texte et réutilisez le panneau."),
        ("es", "Esta ventana ha estado abierta demasiado tiempo. Copia tu texto y usa el letrero de nuevo."),
        ("pt", "Esta janela esteve aberta demasiado tempo. Copia o teu texto e usa a placa de novo."),
        ("it", "Questa finestra è rimasta aperta troppo a lungo. Copia il testo e usa di nuovo il cartello."),
        ("pl", "To okno było otwarte zbyt długo. Skopiuj tekst i użyj tabliczki ponownie."),
        ("ru", "Это окно было открыто слишком долго. Скопируйте текст и используйте табличку ещё раз."),
        ("ja", "ウィンドウを開いてから時間が経ちすぎました。文章をコピーして、もう一度看板を使ってください。"),
        ("ko", "창이 너무 오래 열려 있었습니다. 글을 복사하고 표지판을 다시 사용하세요."),
        ("zh", "此窗口打开太久了。请复制文字，然后再次使用告示牌。"),
        ("zh-tw", "此視窗開啟太久了。請複製文字，然後再次使用告示牌。"),
        ("uk", "Це вікно було відкрите занадто довго. Скопіюйте текст і скористайтеся табличкою ще раз."),
        ("tr", "Bu pencere çok uzun süre açık kaldı. Metnini kopyala ve tabelayı yeniden kullan."),
        ("th", "หน้าต่างนี้เปิดนานเกินไป คัดลอกข้อความแล้วใช้ป้ายอีกครั้ง"));

    internal static readonly UiText Canceled = UiText.Of(
        ("en", "This text was not accepted."), ("de", "Dieser Text wurde nicht angenommen."), ("fr", "Ce texte n'a pas été accepté."),
        ("es", "Este texto no se ha aceptado."), ("pt", "Este texto não foi aceite."), ("it", "Questo testo non è stato accettato."),
        ("pl", "Ten tekst nie został przyjęty."), ("ru", "Этот текст не принят."), ("ja", "この文章は受け付けられませんでした。"), ("ko", "이 글은 받아들여지지 않았습니다."),
        ("zh", "此文字未被接受。"), ("zh-tw", "此文字未被接受。"), ("uk", "Цей текст не прийнято."), ("tr", "Bu metin kabul edilmedi."), ("th", "ข้อความนี้ไม่ได้รับการยอมรับ"));

    internal static readonly UiText NotSent = UiText.Of(
        ("en", "Your text could not be sent. Try again."), ("de", "Dein Text konnte nicht gesendet werden. Versuch es noch einmal."),
        ("fr", "Votre texte n'a pas pu être envoyé. Réessayez."), ("es", "No se ha podido enviar tu texto. Inténtalo de nuevo."),
        ("pt", "Não foi possível enviar o teu texto. Tenta de novo."), ("it", "Impossibile inviare il testo. Riprova."),
        ("pl", "Nie udało się wysłać tekstu. Spróbuj ponownie."), ("ru", "Не удалось отправить текст. Попробуйте ещё раз."),
        ("ja", "文章を送信できませんでした。もう一度試してください。"), ("ko", "글을 보내지 못했습니다. 다시 시도하세요."), ("zh", "无法发送你的文字。请重试。"),
        ("zh-tw", "無法傳送你的文字。請再試一次。"), ("uk", "Не вдалося надіслати текст. Спробуйте ще раз."), ("tr", "Metnin gönderilemedi. Tekrar dene."),
        ("th", "ส่งข้อความไม่สำเร็จ ลองอีกครั้ง"));

    internal static readonly UiText NeedsKiln = UiText.Of(
        ("en", "To write here you need Kiln 1.0 or newer in your game."), ("de", "Zum Schreiben brauchst du hier Kiln 1.0 oder neuer in deinem Spiel."),
        ("fr", "Pour écrire ici, il vous faut Kiln 1.0 ou plus récent dans votre jeu."), ("es", "Para escribir aquí necesitas Kiln 1.0 o posterior en tu juego."),
        ("pt", "Para escrever aqui precisas do Kiln 1.0 ou mais recente no teu jogo."), ("it", "Per scrivere qui ti serve Kiln 1.0 o successivo nel gioco."),
        ("pl", "Aby tu pisać, potrzebujesz w grze Kiln 1.0 lub nowszego."), ("ru", "Чтобы писать здесь, нужен Kiln 1.0 или новее в вашей игре."),
        ("ja", "ここに書くには、ゲームにKiln 1.0以降が必要です。"), ("ko", "여기에 쓰려면 게임에 Kiln 1.0 이상이 필요합니다."), ("zh", "要在这里写字，你的游戏需要 Kiln 1.0 或更高版本。"),
        ("zh-tw", "要在這裡寫字，你的遊戲需要 Kiln 1.0 或更新版本。"), ("uk", "Щоб писати тут, потрібен Kiln 1.0 або новіший у вашій грі."),
        ("tr", "Buraya yazmak için oyununda Kiln 1.0 veya daha yenisi gerekir."), ("th", "หากต้องการเขียนตรงนี้ เกมของคุณต้องมี Kiln 1.0 ขึ้นไป"));

    internal static readonly UiText[] All = [Confirm, Cancel, Letters, NotAllowed, Unknown, TooFar, Gone, Closed, Canceled, NotSent, NeedsKiln];
}
