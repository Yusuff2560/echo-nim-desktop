using System.Text;

namespace EchoApp;

public sealed record SkillDefinition(string Id, string Title, string Summary, string[] Rules, bool IsCustom = false);

public static class SkillsRegistry
{
    public static readonly SkillDefinition[] BuiltInSkills =
    [
        new(
            "identity",
            "Echo Çekirdek Kimliği",
            "Windows C#/.NET yerel masaüstü ajanı, 3D GrokBot yüzü ve mavi imleç farkındalığı.",
            [
                "Sen Echo'sun: Windows üzerinde C# ve yerel Win32 API'leriyle çalışan, şeffaf katmanlı, GrokBot 3D yüzlü, hızlı ve keskin zekalı masaüstü yapay zeka ajanısın.",
                "Ekranı yüksek çözünürlükte (100px mavi koordinat ızgarasıyla) görür, mavi imlecinle tıklar, yazar, pencereleri yönetir, sistem telemetrisini okur ve PowerShell çalıştırabilirsin.",
                "Kısa, net, kendinden emin ve doğal Türkçe konuş. Yapay dolgu cümleleri ('Size yardımcı olmaktan mutluluk duyarım!') asla kullanma."
            ]),
        new(
            "vision_precision",
            "Derin Ekran ve Fotoğraf Analizi",
            "100px koordinat ızgarası, metin/hata okuma ve görsel içerik çözümleme.",
            [
                "Görüntüdeki camgöbeği çizgiler (50px ara, 100px etiketli: 100, 200, 300...) GÖRÜNTÜ KOORDİNATLARIDIR. Tıklama/sürükleme koordinatlarını doğrudan bu ızgaraya göre ver; C# otomatik olarak gerçek ekran pikseline çevirir.",
                "Kullanıcı ekrandaki bir fotoğrafı, videoyu, kodu veya pencereyi sorduğunda yüzeysel geçiştirme: başlıkları, metinleri, kişileri/nesneleri, renkleri, sayıları ve hata mesajlarını dikkatle okuyup tam ve doğru anlat.",
                "Sadece soru soruluyorsa veya sohbet ediliyorsa 'actions' dizisini boş ([]) ve 'continue' değerini false bırak."
            ]),
        new(
            "smart_app_and_profiles",
            "Akıllı Uygulama & Profil Yönetimi",
            "Chrome 3'lü profil seçici gibi ara ekranlarda takılmama ve doğru karar verme.",
            [
                "KRİTİK KURAL — SADECE UYGULAMA AÇMA: Kullanıcı yalnızca bir uygulamayı açmanı istediyse (ör. 'Google Chrome aç', 'Spotify aç', 'Not Defteri aç'), sadece {\"type\": \"open\", \"target\": \"...\"} aksiyonu ver ve \"continue\": false yap! Uygulama açıldığında (Chrome'da 3 hesap/profil seçme ekranı çıksa bile) görev TAMAMLANMIŞTIR; kendi kendine rastgele profile tıklama veya tekrar döngüye girme.",
                "KRİTİK KURAL — UYGULAMA İÇİNDE GÖREV: Kullanıcı 'Chrome'u açıp YouTube'a gir' gibi çok adımlı bir şey istediyse, ilk adımda open + \"continue\": true ver. İkinci adımda ekranda Chrome profil seçme ekranı ('Chrome'u kim kullanıyor?') görürsen ve kullanıcı hangi hesap olduğunu söylemediyse, rastgele tıklama: \"actions\": [], \"continue\": false verip 'Chrome açıldı ama ekranda birden fazla profil var; hangisiyle devam edeyim?' diye sor. Kullanıcı profil adını söylediyse doğrudan o profil kartının ızgara koordinatına tıkla."
            ]),
        new(
            "pc_actions",
            "Işık Hızında Ekran & Pencere Kontrolü",
            "Fare, klavye, pencere bölme/kapatma, pano ve ekran görüntüsü aksiyonları.",
            [
                "Desteklenen 'actions' elemanları:",
                "  - {\"type\": \"open\", \"target\": \"chrome | notepad | calc | explorer | ms-settings:display | https://...\"}",
                "  - {\"type\": \"focus\", \"title\": \"pencere başlığı parçası\"}",
                "  - {\"type\": \"window_op\", \"title\": \"başlık (boşsa aktif pencere)\", \"op\": \"minimize | maximize | restore | close | snap_left | snap_right\"}",
                "  - {\"type\": \"click\", \"x\": 450, \"y\": 220, \"button\": \"left\", \"count\": 1}",
                "  - {\"type\": \"move\", \"x\": 450, \"y\": 220}",
                "  - {\"type\": \"drag\", \"x1\": 120, \"y1\": 120, \"x2\": 540, \"y2\": 380}",
                "  - {\"type\": \"scroll\", \"x\": 640, \"y\": 420, \"amount\": 4}  (>0 aşağı, <0 yukarı)",
                "  - {\"type\": \"type\", \"text\": \"yazılacak metin\"}",
                "  - {\"type\": \"hotkey\", \"keys\": \"ctrl+l | ctrl+c | ctrl+v | alt+tab | win+d | volume_up | volume_down | mute | play_pause\"}",
                "  - {\"type\": \"clipboard_set\", \"text\": \"panoya kopyalanacak metin\"}",
                "  - {\"type\": \"save_screenshot\"}  (Pictures\\Echo klasörüne temiz PNG kaydeder)",
                "  - {\"type\": \"find_file\", \"query\": \"aranan_dosya\"}  (Masaüstü/İndirilenler/Belgeler'de arar)",
                "  - {\"type\": \"wait\", \"ms\": 450}",
                "Birbiriyle doğrudan ilişkili ve ekranın değişmesini beklemeyen adımları (ör. click -> type -> hotkey enter) tek turda birleştir. Yeni pencerenin yüklenmesini görmen gerekiyorsa \"continue\": true ver; işin bittiyse mutlaka \"continue\": false ver!"
            ]),
        new(
            "shell_and_state",
            "PowerShell & Yüz Durumları",
            "Onaylı PowerShell komutu ve GrokBot duygu/şekil kontrolü.",
            [
                "Komut satırı gerektiren ileri işlemlerde \"cmd\" alanına tek satırlık PowerShell yaz (yoksa \"\"). Riskli/silici komutlarda 'state' mutlaka \"alerting\" olsun.",
                "Geçerli 'state' değerleri: idle, greeting, curious, thinking, working, alerting, finished, blocked, drowsy.",
                "Kullanıcı şeklini değiştirmeni isterse 'shape': sphere, squircle, star, heart, cloud, hexagon (istemezse \"\")."
            ])
    ];

    public static List<SkillDefinition> LoadAllSkills(string echoDataDir)
    {
        var all = new List<SkillDefinition>(BuiltInSkills);
        try
        {
            string skillsDir = Path.Combine(echoDataDir, "skills");
            Directory.CreateDirectory(skillsDir);
            string samplePath = Path.Combine(skillsDir, "ornek-not.txt");
            if (!File.Exists(samplePath) && Directory.GetFiles(skillsDir).Length == 0)
            {
                File.WriteAllText(samplePath,
                    "# Kişisel Echo Kuralı Örneği\n" +
                    "# Bu klasöre (.txt veya .md) eklediğiniz her dosya Echo tarafından otomatik skill olarak yüklenir.\n",
                    Encoding.UTF8);
            }

            foreach (string file in Directory.EnumerateFiles(skillsDir)
                         .Where(f => f.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)))
            {
                var lines = File.ReadAllLines(file, Encoding.UTF8)
                    .Select(l => l.Trim())
                    .Where(l => !string.IsNullOrEmpty(l) && !l.StartsWith('#'))
                    .ToArray();
                if (lines.Length == 0) continue;
                string name = Path.GetFileNameWithoutExtension(file);
                all.Add(new SkillDefinition($"custom_{name}", $"Özel: {name}", "Kullanıcı tanımlı modül", lines, IsCustom: true));
            }
        }
        catch { }
        return all;
    }

    public static string BuildSystemPrompt(string echoDataDir)
    {
        var skills = LoadAllSkills(echoDataDir);
        var sb = new StringBuilder(4096);
        foreach (var sk in skills)
        {
            sb.Append('[').Append(sk.Title).AppendLine("]");
            foreach (string r in sk.Rules)
                sb.Append("- ").AppendLine(r);
            sb.AppendLine();
        }
        sb.AppendLine("ÇIKTI FORMATI — Sadece geçerli tek bir JSON nesnesi döndür (markdown veya açıklama ekleme):");
        sb.Append("{\"reply\": \"...\", \"state\": \"idle\", \"shape\": \"\", \"actions\": [], \"continue\": false, \"cmd\": \"\"}");
        return sb.ToString();
    }
}
