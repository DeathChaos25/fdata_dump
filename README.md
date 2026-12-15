# Koei Tecmo .fdata extractor

This is a tool used to extract/dump files from Koei Tecmo games fdata archive format.  

Usage: Drag and Drop the folder containing all the fdata files into the tool's exe (common folder names include "Motor", "fdata_package" and so on), and it will start the extraction process, please note that depending on the game/your HDD speeds this process can take up anywhere up to 2-3 hours on big games and slow HDDs!  

This program supports extracting in "sessions", before extracting a file, it will check if the output file does not already exist, meaning if a file has already been extracted, the program will skip the extraction process on that file and move on, meaning you can dump your fdata files in "sessions" that you can interrupt until you get all the files dumped.
Files are only saved once they're fully extracted, so closing the tool halfway through (or a power cut) won't leave broken half-written files behind, the next run just picks up where it left off.


Currently Confirmed working games:
  - Fate/Samurai Remnant
  - Fairy Tail 2
  - Dynasty Warriors: Origin
  - Rise of the Ronin
  - Atelier Yumia
  - FATAL FRAME II: Crimson Butterfly REMAKE
  - Attack on Titan 3 (filenames supported)
  - Fire Emblem Warriors: Three Hopes
  - Nioh 3

The fdata format (including the variant used by Three Hopes / Nioh 3) is detected automatically, so no extra arguments are needed.


# Optional Command Line arguments
- First argument is always expected to be the input path, this cannot be anywhere else
- (Optional) -v1 -> uses the FEW Three Hopes / Nioh 3 format as a fallback for files whose format can't be detected. You normally won't need this since the format is detected automatically
- (Optional) -l (this is a lowercase L) -> disables (most) logging output from the dumping process, leaving only the start and end messages (may help speed up dumping if your PC isn't too powerful)


# Filename Support

Some games (like Atelier Yumia's Demo) will "accidentally" leave behind some debug .fdata files, these contain .name files which give "hints" we can then use to derive *some* filenames from the files.
The tool finds these on its own (it checks every fdata for .name files before dumping), so you can also just drop extra name fdata into the folder and they'll be picked up.

Newer games (like Attack on Titan 3) go even further and store the exact original names in their .name files, so for those pretty much everything gets a proper name. Some of these names have two parts in fullwidth brackets, like `BSV322_046］［BattleSystem_Dialogue.g1frani`, that's just how the game names them (your console might show them as `][`).



# Language folders

Some games keep localized files in language folders (enUS, jaJP, deDE and so on), and each language has its own version of the same files. fdata found inside a language folder gets dumped into a matching output folder, e.g. `fdata_out/enUS/`, so you get every language's version instead of just one.


# After a dump

When the dump finishes you'll see how many files ended up with real names instead of hashes (something like `1234/1250 files renamed`).

If anything went wrong along the way (a damaged fdata, a file that couldn't be extracted, etc.) the errors are collected in `fdata_out/error.txt`. If you're reporting a problem, attaching that file helps a ton, it includes the tool version and the settings you ran with.


# File grouping
  
Unlike RDB games, FData games do not have traditional file groupings, to this end, this program will attempt to process well known kidssingletondb files to scan for associated file hashes and use those as a grouping method.


# Pre-Processing before a dump

The program will do a few pre-processing passes before dumping your files to ensure the best possible outcome during the dump process, these are:
- The program will scan every fdata for .name files (a quick check that only reads the file headers)
- If found, these fdata files will be processed first in isolation
- Once processed, the program will look for all .name files that were dumped from these fdata
- These name files will then be processed to derive as many filenames as possible from them, once finished, the program will output a filelist-fdata-rdb.csv file with all derived filenames
- (This output csv file can be used with Cethleann during file grouping processes by placing the csv file in Cethleann's folder, and then using the "-g fdata" argument)
- The program will then dump specific "system" fdata files in isolation to extract important kidssingletondb files
- These db files will then be processed into a hashlist that will then be used for grouping (i.e. the program will now have a "CharacterEditor" output folder where the contained G1M are character model)
- After all these pre-processing steps, the program will then proceed with dumping the rest of the fdata files

Sample output from [Ceathleann](https://github.com/yretenai/Cethleann) when building a G1T using the provided names list if it exists:
![cmd screenshot](https://i.imgur.com/wvKClRU.png)  


# Special Thanks
- [TGE](https://github.com/tge-was-taken) - kidsobjdb parsing (not necessary but useful for grouping files when dumping for a cleaner output)
- [Raytwo](https://github.com/Raytwo) - RDB header info (used to fix Rise of the Ronin support)
- [yretenai](https://github.com/yretenai) - Cethleann
