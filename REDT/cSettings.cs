using System;
using System.IO;
using System.Xml;

namespace nsREDT
{
    /// <summary>
    /// Minimal XML key/value settings file: &lt;settings&gt;&lt;key&gt;value&lt;/key&gt;...&lt;/settings&gt;.
    /// Call Save() after a batch of Write() calls.
    /// Originally based on code by Burgpflanze (mycsharp.de).
    /// </summary>
    class cSettings
    {
        private XmlDocument xmlDoc = new XmlDocument();
        private readonly XmlElement root;
        private readonly string path;

        public cSettings(string configPath)
        {
            path = configPath;
            if (File.Exists(path))
            {
                try
                {
                    xmlDoc.Load(path);
                }
                catch (XmlException)
                {
                    xmlDoc = new XmlDocument();     // Corrupt file: start over with defaults.
                }
            }

            root = xmlDoc.DocumentElement;
            if (root == null)
            {
                xmlDoc.AppendChild(xmlDoc.CreateXmlDeclaration("1.0", "UTF-8", "yes"));
                root = xmlDoc.CreateElement("settings");
                xmlDoc.AppendChild(root);
            }
        }

        public string Read(string key, string defValue)
        {
            XmlNode node = root.SelectSingleNode(key);
            return node != null ? node.InnerText : defValue;
        }

        public bool Read(string key, bool defValue)
        {
            bool value;
            return bool.TryParse(Read(key, ""), out value) ? value : defValue;
        }

        public int Read(string key, int defValue)
        {
            int value;
            return int.TryParse(Read(key, ""), out value) ? value : defValue;
        }

        public void Write(string key, object value)
        {
            XmlNode node = root.SelectSingleNode(key) ?? root.AppendChild(xmlDoc.CreateElement(key));
            node.InnerText = Convert.ToString(value);
        }

        public void Save()
        {
            try
            {
                xmlDoc.Save(path);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine("Settings save failed: " + ex.Message);
            }
        }
    }
}
