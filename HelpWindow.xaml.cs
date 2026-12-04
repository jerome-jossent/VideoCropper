using System.Windows;
using System.Windows.Input;

namespace VideoCropper;

/// <summary>Une ligne de la page d'aide : une action / un critère et son explication.</summary>
public sealed record HelpItem(string Command, string Description);

/// <summary>Un groupe de lignes sur un même thème.</summary>
public sealed record HelpSection(string Title, string Intro, IReadOnlyList<HelpItem> Items);

/// <summary>
/// Page d'aide (mode d'emploi). Le contenu est regroupé par thème ; pour le modifier, il suffit d'éditer
/// <see cref="Sections"/> : la mise en page (HelpWindow.xaml) s'adapte toute seule.
/// </summary>
public partial class HelpWindow : Window
{
    public HelpWindow()
    {
        InitializeComponent();
        SectionsList.ItemsSource = Sections;
    }

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Escape or Key.F1)
        {
            Close();
            e.Handled = true;
        }
    }

    static readonly HelpSection[] Sections =
    {
        new("Pour commencer", "L'essentiel en cinq étapes.", new HelpItem[]
        {
            new("1. Ouvrir", "Ctrl+O, clic sur le cadre d'accueil, ou glisser-déposer un fichier vidéo dans la fenêtre."),
            new("2. Se positionner", "Curseur de la timeline, ou flèches ← / → pour avancer image par image."),
            new("3. Recadrer (facultatif)", "Dessiner un rectangle sur l'image : c'est la ROI (région d'intérêt conservée)."),
            new("4. Délimiter", "Placer le début (touche I) et la fin (touche O)."),
            new("5. Exporter", "Bouton « Exporter… ». Le mode (copie, coupe optimisée ou ré-encodage) est choisi automatiquement : voir « Export »."),
        }),

        new("Navigation dans la vidéo",
            "La zone ◀ Image ▶ sous la timeline et les flèches du clavier se comportent exactement de la même façon.",
            new HelpItem[]
        {
            new("Timeline : clic ou glisser", "Place la tête de lecture. Si la lecture était en cours, elle reprend au relâchement."),
            new("Espace", "Lecture / pause. Lancée avant le repère de fin, la lecture s'arrête dessus (aperçu de la découpe)."),
            new("→ ou clic gauche sur la zone", "Image suivante. Maintenu : lecture avec le son."),
            new("← ou clic droit sur la zone", "Image précédente. Maintenu : rembobinage à vitesse réelle (image moins fluide)."),
            new("Maj + ← / →", "Saut d'une seconde."),
            new("Ctrl + ← / → (ou Ctrl + zone)", "Image clé précédente / suivante. Maintenu : sauts répétés."),
            new("Molette", "Zoom de l'image (au-dessus de l'image) ou de la timeline (au-dessus de la timeline)."),
            new("Clic droit ou milieu + glisser", "Déplace la vue (image zoomée ou timeline zoomée)."),
        }),

        new("Début et fin de la sélection", "Seule la partie comprise entre le début et la fin est exportée.", new HelpItem[]
        {
            new("Touches I / O", "Début / fin à la position actuelle. Les boutons de part et d'autre de la zone ◀ Image ▶ font la même chose."),
            new("Clic droit sur la timeline", "Menu « Définir le début / la fin (position actuelle) »."),
            new("Champs Début et Fin", "Saisie en hh:mm:ss.fff, mm:ss ou secondes. Entrée pour valider."),
            new("Réinitialiser la durée", "Bouton à droite des champs : la sélection redevient la vidéo entière."),
            new("Image de fin", "La fin inclut l'image affichée au moment où on la place."),
        }),

        new("Recadrage (ROI)", "Sans ROI, l'image n'est pas modifiée ; avec une ROI, la vidéo est ré-encodée.", new HelpItem[]
        {
            new("Dessiner", "Glisser sur l'image."),
            new("Déplacer / redimensionner", "Faire glisser la ROI, ou ses poignées."),
            new("Effacer", "Clic simple sur l'image, ou bouton « Effacer la ROI »."),
            new("Saisie numérique", "X, Y, Largeur, Hauteur en pixels de l'image affichée. Un champ laissé vide garde sa valeur. Les valeurs sont arrondies au pair (exigence du 4:2:0) et la taille minimale est 16 × 16."),
            new("Rotation", "La ROI suit la rotation choisie dans les options avancées."),
        }),

        new("Images clés",
            "Une image clé est une image complète, décodable seule : c'est le seul endroit où l'on peut couper sans ré-encoder.",
            new HelpItem[]
        {
            new("Traits jaunes sur la timeline", "Positions des images clés (toutes chargées à l'ouverture). Elles apparaissent dès que le zoom permet de les distinguer."),
            new("Cadre jaune autour de ◀ Image ▶", "L'image affichée est une image clé."),
            new("Ctrl + navigation", "Saute d'image clé en image clé, pour placer le début et la fin exactement dessus."),
        }),

        new("Export : ce qui est ré-encodé",
            "L'application choisit seule le mode le moins destructif. Un schéma est fourni dans le README du projet.",
            new HelpItem[]
        {
            new("Copie sans perte",
                "Aucune ROI, rotation ni redimensionnement, et début et fin sur des images clés : le flux vidéo est recopié tel quel. Rien n'est ré-encodé."),
            new("Coupe optimisée",
                "Aucune modification d'image, mais début et/ou fin hors images clés : seuls [début → 1re image clé] et [dernière image clé → fin] sont ré-encodés (même codec, haute qualité). Tout le milieu est copié sans perte. La coupe est exacte à l'image près."),
            new("Ré-encodage complet",
                "ROI, rotation ou redimensionnement. C'est aussi le repli automatique quand la coupe optimisée est impossible (rotation dans les métadonnées, codec autre que H.264 / HEVC, aucun groupe d'images complet dans la sélection, vérification finale échouée). L'encodeur est le même codec que la source."),
            new("Audio", "Toujours copié tel quel, jamais ré-encodé. L'option « Conserver l'audio » permet de le retirer."),
            new("Fichier créé", "MP4. Le nom proposé se termine par _cut (copie ou coupe), _crop (avec ROI) ou _edit (rotation / redimensionnement)."),
        }),

        new("Options avancées (repliées par défaut)",
            "Bouton « Plus d'options d'export », sous la ROI. Elles ne s'appliquent que lorsque la vidéo est ré-encodée.",
            new HelpItem[]
        {
            new("Débit",
                "Proportionnel à la surface (défaut : débit source × surface de sortie / surface source, 1,5 Mbps minimum), identique à la source, personnalisé en Mbps, ou qualité constante (CRF / CQ : plus c'est bas, meilleur c'est)."),
            new("Conserver l'audio", "Décocher pour supprimer la piste son."),
            new("Rotation", "90° horaire, 180° ou 90° anti-horaire, ajoutée à la rotation éventuellement présente dans les métadonnées."),
            new("Redimensionner", "75 %, 50 %, 25 % ou largeur / hauteur personnalisée. Le ratio est toujours conservé."),
            new("Encodeur", "Même codec que la source (x264 / x265). À défaut, un encodeur matériel détecté par test réel : NVENC, QuickSync ou AMF."),
        }),
    };
}
