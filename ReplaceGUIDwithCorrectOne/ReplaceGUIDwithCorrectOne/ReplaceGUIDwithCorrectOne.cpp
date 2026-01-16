#include <iostream>
#include <string>
#include <filesystem>
#include <fstream>
#include <unordered_map>
#include <sstream>
#include <vector>

namespace fs = std::filesystem;

// Simple string replace - much faster than regex
void ReplaceAll(std::string& str, const std::string& from, const std::string& to) {
    size_t pos = 0;
    while ((pos = str.find(from, pos)) != std::string::npos) {
        str.replace(pos, from.length(), to);
        pos += to.length();
    }
}

std::string ReadGUIDFromMeta(const fs::path& metaPath) {
    std::ifstream ifs(metaPath);
    std::string line;
    // Read only the first few lines to find GUID
    while (std::getline(ifs, line)) {
        if (line.find("guid:") != std::string::npos) {
            size_t pos = line.find("guid:") + 6;
            return line.substr(pos, 32);
        }
    }
    return "";
}

int main()
{
    std::string IncorrectGUIDsPath, CorrectGUIDsPath, UnityProjectPath;

    std::cout << "Give the path to the Incorrect guids (the package folder containing them) usually '/Assets/Scripts/[Package]'\n";
    std::getline(std::cin, IncorrectGUIDsPath);
    std::cout << "Give the path where the actual package is that usually being '/Library/PackageCache/[Package]'\n";
    std::getline(std::cin, CorrectGUIDsPath);
    std::cout << "Give the path to the Unity Project's 'Assets' folder '/Assets'\n";
    std::getline(std::cin, UnityProjectPath);

    fs::path path1 = IncorrectGUIDsPath;
    fs::path path2 = CorrectGUIDsPath;
    fs::path path3 = UnityProjectPath;

    if (!fs::exists(path1) || !fs::exists(path2) || !fs::exists(path3)) {
        std::cout << "WTH? a path wasn't valid! double check and try again";
        return 0;
    }

    // Step 1: Build a map of incorrect -> correct GUIDs (single pass)
    std::unordered_map<std::string, std::string> guidMap;
    std::unordered_map<std::string, std::string> incorrectMetaFiles; // filename -> guid

    std::cout << "Building GUID map...\n";

    // Collect incorrect GUIDs
    for (const auto& entry : fs::recursive_directory_iterator(path1)) {
        if (entry.path().extension() != ".meta") continue;

        std::string guid = ReadGUIDFromMeta(entry.path());
        if (!guid.empty()) {
            incorrectMetaFiles[entry.path().filename().string()] = guid;
        }
    }

    // Match with correct GUIDs
    for (const auto& entry : fs::recursive_directory_iterator(path2)) {
        if (entry.path().extension() != ".meta") continue;

        std::string filename = entry.path().filename().string();
        auto it = incorrectMetaFiles.find(filename);
        if (it != incorrectMetaFiles.end()) {
            std::string correctGuid = ReadGUIDFromMeta(entry.path());
            if (!correctGuid.empty()) {
                guidMap[it->second] = correctGuid;
                std::cout << "Mapped: " << it->second << " -> " << correctGuid << "\n";
            }
        }
    }

    if (guidMap.empty()) {
        std::cout << "No GUID mappings found!\n";
        return 0;
    }

    // Step 2: Process Unity project files ONCE
    std::cout << "\nProcessing Unity project files...\n";
    int filesModified = 0;

    for (const auto& entry : fs::recursive_directory_iterator(path3)) {
        if (!entry.is_regular_file()) continue;

        std::ifstream ifs(entry.path(), std::ios::binary);
        std::stringstream buffer;
        buffer << ifs.rdbuf();
        std::string content = buffer.str();
        ifs.close();

        bool modified = false;

        // Replace all incorrect GUIDs in this file
        for (const auto& [incorrectGuid, correctGuid] : guidMap) {
            if (content.find(incorrectGuid) != std::string::npos) {
                ReplaceAll(content, incorrectGuid, correctGuid);
                modified = true;
            }
        }

        if (modified) {
            std::ofstream ofs(entry.path(), std::ios::binary);
            ofs << content;
            std::cout << "Corrected: " << entry.path().filename().string() << "\n";
            filesModified++;
        }
    }

    std::cout << "\nDone! Modified " << filesModified << " files.\n";
    return 0;
}
