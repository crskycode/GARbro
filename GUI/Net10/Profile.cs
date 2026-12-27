using System;
using System.Configuration;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace GARbro.GUI
{
    public partial class App
    {
        internal string ProfileDirectory { get; }

        public App ()
        {
            // Bind all three generated settings classes before any XAML or plugin reads them.
            // Tests can use a disposable parent; never search for a Framework user.config.
            var root = Environment.GetEnvironmentVariable ("GARBRO_NET10_HOME");
            if (string.IsNullOrEmpty (root) || !Path.IsPathFullyQualified (root))
                root = Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData);
            ProfileDirectory = Path.Combine (root, "GARbro.Net10");
            var settings = new ProfileSettings (Path.Combine (ProfileDirectory, "user.config"));
            settings.Bind (GARbro.GUI.Properties.Settings.Default);
            settings.Bind (GameRes.Properties.Settings.Default);
            settings.Bind (GameRes.Formats.Properties.Settings.Default);
            ApplyLanguage();
        }
    }

    // Keep ApplicationSettingsBase's converters, defaults and change notifications. Only
    // the storage boundary differs: a stable, isolated userSettings file across builds.
    internal sealed class ProfileSettings : SettingsProvider
    {
        readonly string m_path;
        readonly XElement m_sections = new XElement ("userSettings");
        public override string ApplicationName { get; set; } = "GARbro.Net10";

        public ProfileSettings (string path)
        {
            Initialize (nameof (ProfileSettings), null);
            m_path = path;
            if (!File.Exists (path))
                return;
            try
            {
                using var reader = XmlReader.Create (path, new XmlReaderSettings {
                    DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 4 << 20
                });
                var user = XDocument.Load (reader, LoadOptions.PreserveWhitespace).Element ("configuration")?.Element ("userSettings");
                if (user == null)
                    throw new XmlException ("Missing userSettings section.");
                m_sections.Add (user.Elements());
            }
            catch (Exception ex) when (ex is XmlException || ex is IOException || ex is UnauthorizedAccessException)
            {
                // Keep the unreadable file for diagnosis, including on normal exit.
                Trace.WriteLine (ex.Message, "GARbro.Net10 settings");
                m_path = null;
            }
        }

        public void Bind (ApplicationSettingsBase settings)
        {
            foreach (SettingsProperty property in settings.Properties)
                property.Provider = this;
            settings.Providers.Clear();
            settings.Providers.Add (this);
        }

        public override SettingsPropertyValueCollection GetPropertyValues (
            SettingsContext context, SettingsPropertyCollection properties)
        {
            var values = new SettingsPropertyValueCollection();
            var section = m_sections.Element ((string)context["GroupName"]);
            foreach (SettingsProperty p in properties)
            {
                var value = new SettingsPropertyValue (p);
                var node = section?.Elements ("setting").FirstOrDefault (s => (string)s.Attribute ("name") == p.Name);
                var data = node?.Element ("value");
                // Never select a type or serialization mode from the file.
                if (data != null && (string)node.Attribute ("serializeAs") == p.SerializeAs.ToString())
                {
                    if (p.SerializeAs == SettingsSerializeAs.String)
                        value.SerializedValue = data.Value;
                    else if (p.SerializeAs == SettingsSerializeAs.Xml)
                        value.SerializedValue = data.Elements().FirstOrDefault()?.ToString();
                }
                values.Add (value);
            }
            return values;
        }

        public override void SetPropertyValues (SettingsContext context, SettingsPropertyValueCollection values)
        {
            if (m_path == null)
                return;
            var name = (string)context["GroupName"];
            var section = new XElement (name);
            foreach (SettingsPropertyValue value in values)
            {
                if (value.UsingDefaultValue || !(value.SerializedValue is string text))
                    continue;
                var mode = value.Property.SerializeAs;
                var data = new XElement ("value");
                if (mode == SettingsSerializeAs.String)
                    data.Value = text;
                else if (mode == SettingsSerializeAs.Xml && text.Length != 0)
                    data.Add (XElement.Parse (text));
                else
                    continue;
                section.Add (new XElement ("setting", new XAttribute ("name", value.Name),
                             new XAttribute ("serializeAs", mode), data));
            }
            m_sections.Element (name)?.Remove();
            m_sections.Add (section);
            Directory.CreateDirectory (Path.GetDirectoryName (m_path));
            string temp = m_path + "." + Guid.NewGuid().ToString ("N");
            try
            {
                new XElement ("configuration", m_sections).Save (temp);
                File.Move (temp, m_path, true);
            }
            finally
            {
                File.Delete (temp);
            }
        }
    }
}
