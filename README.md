
![alt text](https://github.com/jerome-jossent/VideoCropper/blob/main/VideoCropper.gif)

# Video Cropper (WPF / .NET 8)
Recadrage (ROI dessinée à la souris) et découpe temporelle d'une vidéo, via FFmpeg, avec le moins de ré-encodage possible.

## Prérequis
- Windows 10/11, SDK .NET 8 (`winget install Microsoft.DotNet.SDK.8`)
- FFmpeg + ffprobe [download from https://www.gyan.dev/](https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip) : `ffmpeg.exe` / `ffprobe.exe` dans un dossier `ffmpeg/` à côté du `.csproj` (copiés à la compilation), à côté de l'exécutable, ou dans le `PATH` (`winget install Gyan.FFmpeg`)

## Utilisation
1. Ouvrir (ou glisser-déposer) une vidéo.
2. Se positionner avec la timeline ou les flèches ←/→.
3. Dessiner la ROI sur l'image (facultatif).
4. Placer le début (I) et la fin (O).
5. Exporter.

Le mode d'export est choisi automatiquement (voir ci-dessous). Les paramètres de débit, d'audio, de rotation et de taille sont repliés par défaut sous « Plus d'options d'export ».

Le mode d'emploi complet (navigation, raccourcis, ROI, images clés, options) est dans l'application : bouton **❓ Aide** ou touche **F1**.

## Quand l'application ré-encode, et quelle partie

![Schéma : parties copiées sans perte et parties ré-encodées selon le cas](docs/reencodage.svg)

```mermaid
flowchart TD
    X[Export] --> A{ROI, rotation ou<br/>redimensionnement ?}
    A -- oui --> R[Ré-encodage complet<br/>de toute la sélection]
    A -- non --> B{Début et fin sur<br/>des images clés ?}
    B -- oui --> C[Copie sans perte<br/>rien n'est ré-encodé]
    B -- non --> D{Coupe optimisée<br/>possible ?}
    D -- oui --> S[Smart cut : seuls le début et<br/>la fin sont ré-encodés,<br/>le milieu est copié]
    D -- non --> R
```

| Situation | Ré-encodé | Copié sans perte |
|---|---|---|
| Aucune modification d'image, début et fin **sur** des images clés | rien | toute la sélection |
| Aucune modification d'image, début et/ou fin **hors** images clés (coupe optimisée) | `[début → 1re image clé]` et `[dernière image clé → fin]` | `[1re image clé → dernière image clé]` |
| ROI, rotation ou redimensionnement | toute la sélection | rien |
| Coupe optimisée impossible (repli automatique) | toute la sélection | rien |
| Audio, dans tous les cas | rien | toujours copié |

Détails :
- **Image clé** : « sur une image clé » signifie à moins d'une demi-image près. C'est le seul endroit où l'on peut couper un flux vidéo sans le ré-encoder.
- **Coupe optimisée** : les morceaux sont assemblés puis l'audio est recollé d'un seul tenant. La coupe est exacte à l'image près, le nombre d'images du fichier final est vérifié, ainsi que la durée de l'audio par rapport à celle de la vidéo (un écart signale un décalage son/image).
- **Cas où la coupe optimisée n'est pas utilisable** (repli automatique sur un ré-encodage complet, signalé à la fin de l'export) : rotation dans les métadonnées de la vidéo, codec autre que H.264 / HEVC, format de pixel autre que 4:2:0, H.264 10 bits, aucun groupe d'images complet dans la sélection, ou vérification finale en échec. Le smart cut suppose des groupes d'images fermés (cas des caméras GoPro, de la plupart des appareils photo et téléphones).
- **Ré-encodage** : même codec que la source (x264 / x265 ; à défaut un encodeur matériel NVENC, QSV ou AMF, détecté par test réel). Débit par défaut = débit source × (surface de sortie / surface source), 1,5 Mbps minimum.
