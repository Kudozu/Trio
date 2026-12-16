# Trio

Petite appli Windows (C# / .NET 10) qui regroupe sur la barre des tâches :

- **Batteries** des appareils Bluetooth et Logitech (Lightspeed, HID++), autonomie estimée, alertes ;
- **Son** : volume par appli, lecteur (musique/vidéo en cours), sortie audio, paroles ; avec l'extension Firefox (dossier `firefox/`), pause et volume de chaque onglet ;
- **Micro** : couper/réactiver, appuyer pour parler, volume du micro par appli, dictée continue de Windows ;
- **Outils** : profils audio (Jeu, Appel, Musique), Ne pas déranger, luminosité des écrans, capture d'écran ;
- boutons sur l'écran de son choix (multi-écrans), raccourcis clavier globaux.

## Installer
Télécharger `Trio.exe` dans les *Releases*. Il faut le [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (Windows le propose au premier lancement s'il manque).

## Compiler
```
dotnet build -c Release          # version de test (marquée « version de test », pas de mise à jour automatique)
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:Release=true -o publish   # version à publier
```
`Trio.exe --selftest` lance les tests intégrés.
