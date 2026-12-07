## Purpose
Save space by storing only desirable version of a media file.

## How it works
Every file has several sets of metadata, an array: 
1) file name - string
2) location information - object - only for deleted old versions
 - storage type (cloud storage, hdd (with label), etc) - string
 - OS where it was last time acesses - string
3) creation date, string, ISO
4) removing date, string ISO
5) checksum: array of objects 
  - type (CRC, etc) - string
  - value - string
6) size


DB file - per root folder - list of all files under that root folder, each file has this structure described above. In a tree format. For folders should be folder object type {type: folder, name: foldername, files: [{<current file metadata in the form of key: value>, history: [same structure as for the actual file, but only history entries]}]}.

If under the root folder there are several similar DB files they should be merged in one in the most-root current folder. Every run of the tool has the root folder. It considered as the top root.

file uniquenesless is a combination of size and checksum

Checksum should be selecter from config file. it might be one or several different. By default add in config the most relevant, yet compact. And 3 the most popular others.

each entry should have at least one checksum value, otherwise its considered as an incomplete, reported to a user and suggested to clean it up OR calculate those values IF a file with the same name and size present anywhere down the root folder

## Processing
It should be easy to add several processing engines - basically any tools that supports command line. The processing should allow to alter the filetpe it's built for.
There should be an option (checkbox) that define if after processing and verification we should remove the original file. 
Besides that option it should be a criteria in the interface that allows to define wherher processing went well or not. For now it should be based only on size. User can choose how much the new file was decreased in size. Make this setting in percent.
So, if autedelete on success option is selected and the user-defined condition passes then original might be successfully removed. With proper record in the root files verions' DB file. 

## UI
basic UI.
User can choose the root folder, processors and some other options.
User can start processiong in a batch format by specifying a folder. Or specify only 1 file.
It should be possible to specify a subfolder inside the root folder, so the tool process only those files, but still saves it to the root DB.
It should be an option to Sync folder. It's when there were some structural changes in the folders' structure. Sync will update the filenames.

### Video processing
By default it should allow process videos. There should be a tab for video processor options. User can select one. Depending on the selected option it should change the set of the settings - available for each specific processing tool. Currently, I like interface and options of HandBrake tool - when I select video, I have some options like codec selection, compressor - matroska, hardware, etc. So, I want this so far - matroska and hardware as options. Video quality. Make it so far as a resolution selection - percentage from original, same as original, 2K and 4K. If user chooses 4K or 2K it should be obvious if it is bigger then original resolution or smaller.

### Video Verification 
There should be an option of verification.
If available an AI model, take some amount of images from the beginning, middle and end of the video - the original and new one. Compare. if there are the same images then verification passed. If not - not passed.
If it is possible to do without AI then suggest it as an option to me and I will decide whether to include it or not.
Because of encoding, some images at the very same timestamp might be different or unable to restore - do the adaptive comparison of same-ish time frames.
If AI is required then explain how to enable it

### Audio
Separate tab, skip for now. No UI so far

### Images
Separate tab, skip for now. No UI so far

## Technologies
I need cross-platform GUI. If possible - using C#. If it's not very fancy and stable - then let it be Python. Assess both and ask me for the final decision.
Unit tests is must-have for the tool. Follow AAA for them.
DB is a json file. Formatted or compacted. By default it should be compacted but also. Make a setting in settings file in what format to store the file. Anyway, it should process both independant of the setting.
Logging should be enoght to vind the reason. Despite of GUI it should write clear logs in the console and to a logs file. Each session - a separate logfile.

Only UI, logging and videoprocessing in the 1st phase so far