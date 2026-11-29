Fixed: Quest names in the Quests tab for newly added quests
Quests rebuilt from the game's own files or from a quest site keep their names as plain words instead of as a game text key. The Quests tab, the quest book, the quest tree and the Quest Editor only looked up text keys, so these quests showed their quest code (such as AH-BALE-ENC-001) instead of their name (Here There Be Monsters). They now show their real names.
Where: Ahziael, the Quests page (every tab), and the .questbook chat command.
Test: after the server starts, open Quests, pick Ahmarra and look for Here There Be Monsters; it shows by name, not by code.
